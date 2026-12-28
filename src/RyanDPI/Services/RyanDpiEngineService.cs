using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using RyanDPI.Models;
using RyanDPI.Vpn;

namespace RyanDPI.Services
{
    public sealed class RyanDpiEngineService
    {
        // Distinct from RyanDPI.exe so ProxiFyre's service-tag exclusion ("RyanDpiEngine")
        // excludes ciadpi's Windows service without excluding the RyanDPI.exe GUI self-test!
        public const string EngineServiceName = "RyanDpiEngine";
        public const string RouterServiceName = "ProxiFyreService";
        public const string NdisDriverServiceName = "NDISRD";
        public const string NetworkStoreInterfaceServiceName = "nsi";
        public const string NetworkWatchTaskName = "RyanDpiNetworkWatch";

        // Explicit SCM boot ordering for ProxiFyreService: wait for WinpkFilter (NDISRD),
        // Network Store Interface (nsi, required for adapter/IP enumeration on cold boot),
        // and RyanDpiEngine so ProxiFyre starts immediately via AUTO_START without Windows's 2-minute Delayed-Auto wait.
        public static readonly string[] RouterServiceDependencies =
        {
            NdisDriverServiceName,
            NetworkStoreInterfaceServiceName,
            EngineServiceName
        };

        public static readonly string InstallRootDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RyanPrivacy");
        public static readonly string LegacyInstallRootDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RyanDPI");

        // Runtime config/state/log directory ONLY — NEVER copy .exe/.dll/.sys binaries at runtime!
        public static readonly string RuntimeDataDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RyanPrivacy", "runtime");
        public static readonly string EngineRootDir = RuntimeDataDir;
        public static readonly string LegacyEngineRootDir = Path.Combine(LegacyInstallRootDir, "engine");
        public static readonly string LegacyFallbackProxiFyreRoot =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RyanDPI");

        public static string AppBaseDir => AppDomain.CurrentDomain.BaseDirectory;
        public static string BundledResDir => Path.Combine(AppBaseDir, "res");

        // All engine binaries execute directly IN-PLACE from {app}\res\... (zero binary self-copying!)
        public static string EngineByeDpiDir => Path.Combine(BundledResDir, "byedpi");
        public static string EngineProxiFyreDir => Path.Combine(BundledResDir, "proxifyre");
        public static string EngineDnsCryptDir => Path.Combine(BundledResDir, "dnscrypt-proxy");
        public static string EngineUsqueDir => Path.Combine(BundledResDir, "usque");
        public static string EnginePsiphonDir => Path.Combine(BundledResDir, "psiphon");
        public static string EngineWinWsDir => Path.Combine(BundledResDir, "winws");

        public static string EngineCiadpiExe => Path.Combine(EngineByeDpiDir, "ciadpi.exe");
        public static string EngineProxiFyreExe => Path.Combine(EngineProxiFyreDir, "ProxiFyre.exe");
        public static string EngineProxiFyreConfig => Path.Combine(EngineProxiFyreDir, "app-config.json");
        public static string EngineDnsCryptExe => Path.Combine(EngineDnsCryptDir, "dnscrypt-proxy.exe");
        public static string EngineUsqueExe => Path.Combine(EngineUsqueDir, "usque.exe");
        public static string EngineUsqueConfig => Path.Combine(RuntimeDataDir, "usque", "config.json");
        public static string EnginePsiphonExe => Path.Combine(EnginePsiphonDir, "psiphon-tunnel-core.exe");
        public static string EnginePsiphonUsqueExe => EngineUsqueExe;
        public static string EnginePsiphonDataDir => Path.Combine(RuntimeDataDir, "psiphon");
        public static string EngineWinWsExe => Path.Combine(EngineWinWsDir, "winws.exe");
        public static string EngineWinWsArgsFile => Path.Combine(RuntimeDataDir, "winws-args.txt");
        public static string OwnHostExe => Environment.ProcessPath ?? Path.Combine(AppBaseDir, "RyanPrivacy.exe");
        public static string EngineNetworkWatchScript => Path.Combine(LegacyEngineRootDir, "network-watch.ps1");
        public static string EngineLastNetworkStateFile => Path.Combine(LegacyEngineRootDir, "last_net.txt");

        public static string ActiveProxiFyreDir => EngineProxiFyreDir;
        public static string ActiveProxiFyreExe => EngineProxiFyreExe;
        public static string ActiveProxiFyreConfig => EngineProxiFyreConfig;

        // Direct in-session WinWS child process (default for Russia TSPU when StartWithWindows is OFF:
        // zero CreateServiceW, zero self-wrapper service, clean immediate WinDivert release on Pause/Close!)
        private static readonly object InSessionWinWsLock = new();
        private static Process? _inSessionWinWsProcess;

        public static bool IsInSessionWinWsRunning
        {
            get
            {
                lock (InSessionWinWsLock)
                {
                    try
                    {
                        return _inSessionWinWsProcess != null && !_inSessionWinWsProcess.HasExited;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
        }

        public static int? ActiveInSessionWinWsPid
        {
            get
            {
                lock (InSessionWinWsLock)
                {
                    try
                    {
                        return (_inSessionWinWsProcess != null && !_inSessionWinWsProcess.HasExited)
                            ? _inSessionWinWsProcess.Id
                            : null;
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
        }

        public static bool StartInSessionWinWs(RyanDpiSettings settings)
        {
            StopInSessionWinWs(releaseWinDivert: false);
            if (!File.Exists(EngineWinWsExe))
            {
                LogService.Error($"Bundled Russia TSPU WinWS binary missing: {EngineWinWsExe}");
                return false;
            }

            try
            {
                Directory.CreateDirectory(RuntimeDataDir);
                var ruPreset = RussiaTspuStrategyService.FindPresetOrDefault(settings.ActiveRussiaStrategyId, RussiaDpiEngine.KernelWinWs);
                var wsArgs = RussiaTspuStrategyService.BuildWinWsArguments(ruPreset, EngineWinWsDir, settings);
                File.WriteAllLines(EngineWinWsArgsFile, wsArgs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                var psi = new ProcessStartInfo
                {
                    FileName = EngineWinWsExe,
                    WorkingDirectory = EngineWinWsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var tok in wsArgs) psi.ArgumentList.Add(tok);

                var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LogService.Info($"[winws] {e.Data}"); };
                proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LogService.Warn($"[winws] {e.Data}"); };

                lock (InSessionWinWsLock)
                {
                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    _inSessionWinWsProcess = proc;
                }

                Thread.Sleep(450);
                if (proc.HasExited)
                {
                    LogService.Error($"In-session winws.exe exited prematurely (code {proc.ExitCode}).");
                    StopInSessionWinWs(releaseWinDivert: true);
                    return false;
                }

                LogService.Info($"Started bundled winws.exe directly in-session (PID {proc.Id}, strategy='{ruPreset.Name}', zero service registration).");
                return true;
            }
            catch (Exception ex)
            {
                LogService.Error($"Failed to start in-session winws.exe: {ex.Message}");
                StopInSessionWinWs(releaseWinDivert: true);
                return false;
            }
        }

        public static void StopInSessionWinWs(bool releaseWinDivert = true)
        {
            bool stoppedAny = false;
            lock (InSessionWinWsLock)
            {
                var p = _inSessionWinWsProcess;
                _inSessionWinWsProcess = null;
                if (p != null)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(2500);
                            stoppedAny = true;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }

            if (stoppedAny && releaseWinDivert)
            {
                Thread.Sleep(250);
                ServiceControlHelper.ReleaseWinDivertDriverIfUnused(ownWinWsStopped: true);
            }
        }

        public void StopInSessionWinWsOnExit()
        {
            if (IsInSessionWinWsRunning)
            {
                LogService.Info("App closing — stopping in-session WinWS cleanly and releasing WinDivert...");
                StopInSessionWinWs(releaseWinDivert: true);
            }
        }

        // RyanPrivacy's own legacy service name ONLY (NEVER touch external third-party DPI/VPN services!)
        private static readonly string[] OwnLegacyServices =
        {
            "RyanDPI" // Previous v2.0.0 service name (migrated cleanly to RyanDpiEngine)
        };

        private static readonly string[] ProxiFyreAllowedFiles =
        {
            "ProxiFyre.exe",
            "ProxiFyre.exe.config",
            "ProxiFyre.Configuration.dll",
            "socksify.dll",
            "Newtonsoft.Json.dll",
            "NLog.dll",
            "NLog.config",
            "Topshelf.dll"
        };

        private readonly DnsService _dnsService;

        public RyanDpiEngineService()
        {
            _dnsService = new DnsService(RuntimeDataDir);
        }

        public DnsService Dns => _dnsService;

        private static string BuildNativeEngineBinPath(RyanDpiSettings settings)
        {
            if (settings.UsesKernelWinWsEngine)
            {
                return $"\"{OwnHostExe}\" --service-winws \"{EngineWinWsExe}\" \"{EngineWinWsArgsFile}\"";
            }
            if (settings.UsesBuiltInUsqueService)
            {
                return $"\"{OwnHostExe}\" --service-psiphon \"{EnginePsiphonExe}\" \"{EnginePsiphonUsqueExe}\" \"{EnginePsiphonDataDir}\" {RyanDpiSettings.UsqueSocksPort}";
            }
            return $"\"{EngineCiadpiExe}\" {settings.BuildCiadpiArguments()}";
        }

        public async Task<RyanDpiStatus> GetStatusAsync()
        {
            return await Task.Run(() =>
            {
                bool inSessionWinWs = IsInSessionWinWsRunning;
                var engineState = inSessionWinWs
                    ? ComponentState.Running
                    : ServiceControlHelper.QueryServiceState(EngineServiceName);
                var routerState = ServiceControlHelper.QueryServiceState(RouterServiceName);
                var dnsState = _dnsService.GetDnsCryptState();
                var ndisInstalled = ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.NotInstalled;

                bool isKernelWinWs = inSessionWinWs;
                if (!isKernelWinWs && engineState != ComponentState.NotInstalled)
                {
                    var binPath = ServiceControlHelper.QueryServiceBinaryPath(EngineServiceName);
                    isKernelWinWs = binPath.Contains("--service-winws", StringComparison.OrdinalIgnoreCase);
                }

                var legacyFound = new List<string>();
                foreach (var svc in OwnLegacyServices)
                {
                    if (ServiceControlHelper.QueryServiceState(svc) != ComponentState.NotInstalled)
                    {
                        legacyFound.Add(svc);
                    }
                }

                return new RyanDpiStatus
                {
                    EngineState = engineState,
                    RouterState = routerState,
                    DnsProxyState = dnsState,
                    NdisDriverInstalled = ndisInstalled,
                    IsKernelWinWsMode = isKernelWinWs,
                    KeepingUserSecureDns = _dnsService.LastPreservedUserSecureDns,
                    HasLegacyServices = legacyFound.Count > 0,
                    DetectedLegacyServices = legacyFound
                };
            });
        }

        public async Task<OperationResult> InstallAndEnableAsync(
            RyanDpiSettings settings,
            IProgress<InstallProgressUpdate>? progress = null)
        {
            const int totalSteps = 5;

            try
            {
                if (settings.Region == RegionPreset.Brazil &&
                    settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 &&
                    !TryParseEndpoint(settings.CustomSocksEndpoint, out _, out _))
                {
                    return new OperationResult
                    {
                        Success = false,
                        Message = LocalizationService.T("Msg_CustomSocksInvalid")
                    };
                }

                LogService.Info("=== Starting RyanDPI Full System Installation ===");

                // Strictly read-only conflict notice (NEVER stops or kills external processes/services!)
                var conflict = ExternalDpiConflictService.DetectConflicts(ownWinWsRunningOverride: false);
                if (conflict.HasConflicts)
                {
                    LogService.Warn($"[ExternalDPI Notice] {conflict.BannerMessage}");
                    if (settings.UsesKernelWinWsEngine && conflict.HasExternalDpiConflicts)
                    {
                        return new OperationResult
                        {
                            Success = false,
                            Message = conflict.BannerMessage
                        };
                    }
                }

                // Step 1: Clean up ONLY RyanPrivacy's own prior services
                progress?.Report(new InstallProgressUpdate
                {
                    StepIndex = 1,
                    TotalSteps = totalSteps,
                    Title = LocalizationService.T("Step1_Title"),
                    Detail = LocalizationService.T("Step1_Detail")
                });
                await CleanupOwnServicesAsync(includeCurrentRyanDpi: true);

                // Step 2: Prerequisites (Kernel WinWS skips NDISRD/ProxiFyre completely; ByeDPI/Brazil need NDISRD + VC++)
                progress?.Report(new InstallProgressUpdate
                {
                    StepIndex = 2,
                    TotalSteps = totalSteps,
                    Title = LocalizationService.T("Step2_Title"),
                    Detail = LocalizationService.T("Step2_Detail")
                });
                bool ndisNeedsReboot = false;
                if (!settings.UsesKernelWinWsEngine)
                {
                    var (prereqOk, rebootFlag) = await EnsurePrerequisitesAsync();
                    ndisNeedsReboot = rebootFlag;
                    if (!prereqOk)
                    {
                        return new OperationResult
                        {
                            Success = false,
                            Message = LocalizationService.T("Msg_NdisFailed")
                        };
                    }
                }

                // Step 3: Stage binaries to C:\Program Files\RyanDPI\engine + write config
                progress?.Report(new InstallProgressUpdate
                {
                    StepIndex = 3,
                    TotalSteps = totalSteps,
                    Title = LocalizationService.T("Step3_Title"),
                    Detail = LocalizationService.T("Step3_Detail")
                });
                var stageOk = await StageEngineAndConfigAsync(settings);
                if (!stageOk)
                {
                    return new OperationResult
                    {
                        Success = false,
                        Message = LocalizationService.T("Msg_StageFailed")
                    };
                }

                // Step 4: Non-destructive DNS protection (preserves Windows 11 Secure DNS when enabled!) + Firewall rules
                progress?.Report(new InstallProgressUpdate
                {
                    StepIndex = 4,
                    TotalSteps = totalSteps,
                    Title = LocalizationService.T("Step4_Title"),
                    Detail = LocalizationService.T("Step4_Detail")
                });
                var bundledDnsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "dnscrypt-proxy");
                var dnsRes = await _dnsService.ApplyDnsModeDetailedAsync(settings.DnsMode, bundledDnsDir, settings.PreserveExistingSecureDns);
                LogService.Info($"DNS step result: {dnsRes.Summary} (ok={dnsRes.Success}, preservedUserDoH={dnsRes.PreservedUserSecureDns})");

                // Kernel WinWS handles packets directly via WinDivert64.sys — skip Windows Firewall mutations completely!
                if (!settings.UsesKernelWinWsEngine)
                {
                    await ConfigureFirewallRulesAsync(settings);
                }

                // Step 5: Register & start RyanDpiEngine (+ ProxiFyreService for non-WinWS modes)
                progress?.Report(new InstallProgressUpdate
                {
                    StepIndex = 5,
                    TotalSteps = totalSteps,
                    Title = LocalizationService.T("Step5_Title"),
                    Detail = LocalizationService.T("Step5_Detail")
                });

                var engineStarted = await InstallAndStartEngineServiceAsync(settings);
                if (!engineStarted)
                {
                    return new OperationResult
                    {
                        Success = false,
                        Message = LocalizationService.T("Msg_EngineStartFailed")
                    };
                }

                if (!settings.UsesKernelWinWsEngine)
                {
                    var routerStarted = await InstallAndStartRouterServiceAsync(settings);
                    if (!routerStarted)
                    {
                        if (ndisNeedsReboot)
                        {
                            LogService.Warn("ProxiFyreService is installed and will activate after reboot once NDISRD initializes.");
                            return new OperationResult
                            {
                                Success = true,
                                RequiresReboot = true,
                                Message = LocalizationService.T("Msg_RebootNeeded")
                            };
                        }

                        var rootReason = DetectRootAclPolicyFailure(ActiveProxiFyreExe);
                        return new OperationResult
                        {
                            Success = false,
                            Message = LocalizationService.T("Msg_RouterStartFailed"),
                            RootAclPolicyFailureReason = rootReason
                        };
                    }
                }
                else
                {
                    // Kernel WinWS handles packets directly at kernel level — keep ProxiFyre stopped!
                    ServiceControlHelper.StopService(RouterServiceName);
                }

                // Ensure any old RyanDpiNetworkWatch scheduled task from previous versions is removed cleanly
                RemoveNetworkWatchTask();
                NativeDnsFlush.Flush();

                LogService.Info("=== RyanDPI installed and running smoothly across all applications ===");
                return new OperationResult
                {
                    Success = true,
                    RequiresReboot = false,
                    Message = LocalizationService.Tf("Msg_InstallSuccess", dnsRes.Summary)
                };
            }
            catch (Exception ex)
            {
                LogService.Error($"Installation failed: {ex.Message}");
                return new OperationResult
                {
                    Success = false,
                    Message = LocalizationService.Tf("Msg_InstallError", ex.Message)
                };
            }
        }

        public async Task<OperationResult> StartAsync(RyanDpiSettings settings)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    LogService.Info("Starting RyanDPI services...");

                    // Re-apply non-destructive DNS protection on resume (preserves Windows 11 Secure DNS when enabled!)
                    if (settings.DnsMode != DnsProtectionMode.KeepSystemDns)
                    {
                        var bundledDnsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "dnscrypt-proxy");
                        await _dnsService.ApplyDnsModeDetailedAsync(settings.DnsMode, bundledDnsDir, settings.PreserveExistingSecureDns);
                    }

                    // Russia (TSPU) Kernel WinWS path: native WinDivert64.sys kernel engine — zero ProxiFyre / NDISRD / Firewall mutations!
                    if (settings.UsesKernelWinWsEngine)
                    {
                        var conflict = ExternalDpiConflictService.DetectConflicts(ownWinWsRunningOverride: false);
                        if (conflict.HasExternalDpiConflicts)
                        {
                            return new OperationResult
                            {
                                Success = false,
                                Message = conflict.BannerMessage
                            };
                        }

                        ServiceControlHelper.StopService(RouterServiceName);
                        await StageEngineAndConfigAsync(settings);

                        if (!settings.StartWithWindows)
                        {
                            // Default clean in-session execution (no CreateServiceW, exits cleanly on Pause/App Close)
                            ServiceControlHelper.StopService(EngineServiceName);
                            if (!StartInSessionWinWs(settings))
                                return new OperationResult { Success = false, Message = LocalizationService.T("Msg_StartEngineFail") };
                        }
                        else if (ServiceControlHelper.QueryServiceState(EngineServiceName) == ComponentState.NotInstalled)
                        {
                            var ok = await InstallAndStartEngineServiceAsync(settings);
                            if (!ok)
                                return new OperationResult { Success = false, Message = LocalizationService.T("Msg_StartEngineFail") };
                        }
                        else if (ServiceControlHelper.QueryServiceState(EngineServiceName) != ComponentState.Running)
                        {
                            var (wsOk, wsErr) = ServiceControlHelper.StartService(EngineServiceName, 10000);
                            if (!wsOk)
                                LogService.Warn($"{EngineServiceName} (WinWS) native start err={wsErr}");
                            if (!wsOk && !await WaitForServiceRunningAsync(EngineServiceName, 6000))
                                return new OperationResult { Success = false, Message = LocalizationService.T("Msg_StartEngineFail") };
                        }

                        LogService.Info("RyanDPI Russia TSPU Kernel WinWS engine is now running.");
                        return new OperationResult { Success = true, Message = LocalizationService.T("Msg_Started") };
                    }

                    // 1. Ensure Windows Packet Filter (NDISRD) driver is installed and running
                    var ndisState = ServiceControlHelper.QueryServiceState(NdisDriverServiceName);
                    if (ndisState == ComponentState.NotInstalled)
                    {
                        LogService.Warn("NDISRD driver is not installed — running prerequisite installer...");
                        var (prereqOk, ndisReboot) = await EnsurePrerequisitesAsync();
                        if (!prereqOk)
                        {
                            return new OperationResult
                            {
                                Success = false,
                                Message = LocalizationService.T("Msg_NdisFailed")
                            };
                        }
                        if (ndisReboot && ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.Running)
                        {
                            return new OperationResult
                            {
                                Success = false,
                                RequiresReboot = true,
                                Message = LocalizationService.T("Msg_RebootNeeded")
                            };
                        }
                    }
                    else if (ndisState != ComponentState.Running)
                    {
                        var (ndisOk, ndisErr) = ServiceControlHelper.StartService(NdisDriverServiceName, 15000);
                        LogService.Info($"NDISRD native start ok={ndisOk}, err={ndisErr}");
                    }

                    if (!await WaitForServiceRunningAsync(NdisDriverServiceName, 3000))
                    {
                        LogService.Error("NDISRD driver is not running — a Windows reboot is required to initialize Windows Packet Filter.");
                        return new OperationResult
                        {
                            Success = false,
                            RequiresReboot = true,
                            Message = LocalizationService.T("Msg_RebootNeeded")
                        };
                    }

                    // 2. Ensure ProxiFyre's required VC++ x64 runtime DLLs actually load from System32
                    var missingVcDlls = GetMissingVcRedistDlls();
                    if (missingVcDlls.Count > 0)
                    {
                        LogService.Warn($"Broken or missing VC++ x64 runtime DLLs ({string.Join(", ", missingVcDlls)}) — repairing VC++ Redistributable...");
                        await EnsurePrerequisitesAsync(forceRepairVc: true);
                    }

                    // 3. Start RyanDPI engine first (install it cleanly if missing, or self-heal stale binPath!)
                    int engStartErr = 0;
                    var engStateNow = ServiceControlHelper.QueryServiceState(EngineServiceName);
                    if (engStateNow == ComponentState.NotInstalled)
                    {
                        LogService.Warn($"{EngineServiceName} service missing during Start — installing cleanly...");
                        await StageEngineAndConfigAsync(settings);
                        var installedEng = await InstallAndStartEngineServiceAsync(settings);
                        if (!installedEng)
                        {
                            return new OperationResult
                            {
                                Success = false,
                                Message = LocalizationService.T("Msg_StartEngineFail")
                            };
                        }
                    }
                    else
                    {
                        // Self-heal stale/wrong service binary path (e.g. switched region to Brazil or upgraded from legacy RyanDPI\engine\)
                        var currentBin = ServiceControlHelper.QueryServiceBinaryPath(EngineServiceName);
                        var expectedBin = BuildNativeEngineBinPath(settings);
                        if (!string.Equals(currentBin.Trim(), expectedBin.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            LogService.Info($"Updating stale {EngineServiceName} binPath natively for {settings.Region}...");
                            ServiceControlHelper.StopService(RouterServiceName);
                            ServiceControlHelper.StopService(EngineServiceName);
                            await StageEngineAndConfigAsync(settings);
                            var displayName = settings.UsesBuiltInUsqueService
                                ? "RyanDPI Geo-Unblock Engine (US MASQUE)"
                                : "RyanDPI Engine";
                            var desc = settings.UsesBuiltInUsqueService
                                ? "RyanDPI Discord-only zero-game-lag US TCP+UDP Geo-Unblock split-tunnel engine."
                                : "RyanDPI local full-speed DPI bypass engine.";
                            ServiceControlHelper.CreateOrUpdateServiceNative(
                                EngineServiceName, displayName, desc, expectedBin,
                                autoStart: settings.StartWithWindows);
                            engStateNow = ServiceControlHelper.QueryServiceState(EngineServiceName);
                        }

                        if (engStateNow != ComponentState.Running)
                        {
                            var (engOk, err) = ServiceControlHelper.StartService(EngineServiceName, 15000);
                            engStartErr = err;
                            if (!engOk)
                            {
                                LogService.Warn($"{EngineServiceName} native start failed (Win32 error {err}).");
                            }
                        }
                    }

                    var serviceRunning = await WaitForServiceRunningAsync(EngineServiceName, 8000);
                    var portReady = serviceRunning && await WaitForLocalSocksPortAsync(settings.ActiveLocalEnginePort, settings.UsesBuiltInUsqueService ? 18000 : 5000);
                    if (portReady && settings.UsesBuiltInUsqueService)
                    {
                        // Wait for Psiphon US -> Cloudflare WARP MASQUE US chain (127.0.0.1:1082) to pass live traffic
                        var tunnelReady = await WaitForUsqueTunnelReadyAsync(settings.ActiveLocalEnginePort, 28000);
                        if (!tunnelReady)
                        {
                            LogService.Warn("Brazil US WARP MASQUE Geo-Tunnel did not finish handshake within 28s (will keep retrying and rotating US/CA/EU regions in background).");
                            LogUsqueTail();
                        }
                    }
                    if (!portReady)
                    {
                        var engBin = ServiceControlHelper.QueryServiceBinaryPath(EngineServiceName);
                        LogService.Error($"RyanDPI engine failed verification (serviceRunning={serviceRunning}, port=127.0.0.1:{settings.ActiveLocalEnginePort}, win32Err={engStartErr}, bin={engBin}).");
                        if (settings.UsesBuiltInUsqueService) LogUsqueTail();
                        return new OperationResult
                        {
                            Success = false,
                            Message = LocalizationService.T("Msg_StartEngineFail")
                        };
                    }

                    // 4. Self-check ProxiFyre folder protection natively (strips CREATOR OWNER S-1-3-0 if present!),
                    //    heal ProxiFyreService registration, and start router cleanly!
                    var (prePolChecked, prePolOk, _) = CheckProxiFyreInstallLocationPolicy(ActiveProxiFyreExe);
                    if (prePolChecked && !prePolOk)
                    {
                        InstallHealthService.EnsureProxiFyreFolderProtectedNative(ActiveProxiFyreDir);
                    }

                    int rtrStartErr = 0;
                    bool routerRunning;
                    if (ServiceControlHelper.QueryServiceState(RouterServiceName) == ComponentState.NotInstalled)
                    {
                        LogService.Warn($"{RouterServiceName} service missing during Start — registering cleanly...");
                        PrepareProxiFyreConfig(settings);
                        routerRunning = await InstallAndStartRouterServiceAsync(settings);
                    }
                    else
                    {
                        EnsureProxiFyreServiceConfigured(settings.StartWithWindows);
                        if (ServiceControlHelper.QueryServiceState(RouterServiceName) != ComponentState.Running)
                        {
                            var (rtrOk, err) = ServiceControlHelper.StartService(RouterServiceName, 20000);
                            rtrStartErr = err;
                            if (!rtrOk)
                            {
                                LogService.Warn($"{RouterServiceName} native start failed (Win32 error {err}).");
                            }
                        }
                        routerRunning = await WaitForServiceRunningAsync(RouterServiceName, 6000);
                    }

                    // 5. Automatic one-shot self-repair if ProxiFyreService still failed to reach Running
                    if (!routerRunning)
                    {
                        LogProxiFyreFailureDiagnostics(rtrStartErr != 0 ? new CommandResult(rtrStartErr, string.Empty, $"Win32 error {rtrStartErr}") : null);
                        LogService.Warn("ProxiFyreService did not reach Running state — running automatic self-repair (VC++ check, config refresh & native service re-registration)...");

                        bool vcBroken = GetMissingVcRedistDlls().Count > 0;
                        var (_, repairReboot) = await EnsurePrerequisitesAsync(forceRepairVc: vcBroken);
                        PrepareProxiFyreConfig(settings);
                        await ConfigureFirewallRulesAsync(settings);

                        // Ensure engine is still running after repair prep
                        if (ServiceControlHelper.QueryServiceState(EngineServiceName) != ComponentState.Running)
                        {
                            ServiceControlHelper.StartService(EngineServiceName, 15000);
                            await WaitForServiceRunningAsync(EngineServiceName, 6000);
                        }

                        routerRunning = await InstallAndStartRouterServiceAsync(settings);
                        if (!routerRunning)
                        {
                            bool ndisNotRunning = ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.Running;
                            if (ndisNotRunning || repairReboot)
                            {
                                return new OperationResult
                                {
                                    Success = false,
                                    RequiresReboot = true,
                                    Message = LocalizationService.T("Msg_RebootNeeded")
                                };
                            }
                            var rootReason = DetectRootAclPolicyFailure(ActiveProxiFyreExe);
                            return new OperationResult
                            {
                                Success = false,
                                Message = LocalizationService.T("Msg_StartRouterFail"),
                                RootAclPolicyFailureReason = rootReason
                            };
                        }

                        LogService.Info("Automatic ProxiFyreService self-repair succeeded!");
                    }

                    // Apply QUIC UDP/443 -> TCP/443 fallback + WireGuard Harmony rules and flush stale poisoned DNS cache
                    await ConfigureFirewallRulesAsync(settings);
                    NativeDnsFlush.Flush();

                    LogService.Info("RyanDPI services are now running.");
                    return new OperationResult { Success = true, Message = LocalizationService.T("Msg_Started") };
                }
                catch (Exception ex)
                {
                    LogService.Error($"Start failed: {ex.Message}");
                    return new OperationResult { Success = false, Message = ex.Message };
                }
            });
        }

        public async Task<OperationResult> StopAsync()
        {
            return await Task.Run(async () =>
            {
                try
                {
                    LogService.Info("Pausing RyanDPI services...");
                    // Stop in-session WinWS + router BEFORE local SOCKS engine
                    StopInSessionWinWs(releaseWinDivert: false);
                    ServiceControlHelper.StopService(RouterServiceName);
                    ServiceControlHelper.StopService(EngineServiceName);
                    KillEngineProcesses(includeDnsCrypt: false);
                    Thread.Sleep(250);
                    ServiceControlHelper.ReleaseWinDivertDriverIfUnused(ownWinWsStopped: true);
                    RemoveQuicBlockRule();

                    // Phase 3 Non-Destructive DNS Restore: if RyanPrivacy applied managed DNS from a snapshot,
                    // restore exact original Windows DNS + Secure DNS (DoH) immediately when paused!
                    if (_dnsService.HasPendingDnsSnapshot())
                    {
                        var (restored, report) = await _dnsService.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: false);
                        LogService.Info($"[Pause] Restored pre-RyanPrivacy DNS/DoH snapshot (ok={restored}).");
                    }

                    LogService.Info("RyanDPI paused cleanly. Direct internet routing restored.");
                    return new OperationResult { Success = true, Message = LocalizationService.T("Msg_Paused") };
                }
                catch (Exception ex)
                {
                    LogService.Error($"Stop failed: {ex.Message}");
                    return new OperationResult { Success = false, Message = ex.Message };
                }
            });
        }

        /// <summary>
        /// Crash recovery on next launch: if RyanDpiEngine is NOT running while an un-restored DNS/DoH snapshot
        /// exists on disk (e.g. abrupt power loss), cleanly restore the user's original Windows DNS & DoH!
        /// </summary>
        public async Task RecoverStaleDnsSnapshotIfEngineStoppedAsync()
        {
            if (!_dnsService.HasPendingDnsSnapshot()) return;
            var status = await GetStatusAsync();
            if (status.EngineState != ComponentState.Running)
            {
                LogService.Warn("[Crash Recovery] Found un-restored DNS/DoH snapshot while RyanDPI is stopped — restoring original Windows DNS & Secure DNS...");
                await _dnsService.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: false);
            }
        }

        /// <summary>
        /// Pure, unit-testable startup self-heal gate:
        /// Returns true ONLY when auto-start is enabled for a ProxiFyre-routed region, RyanDpiEngine is
        /// already running (meaning the user did NOT pause RyanDPI), and ProxiFyreService is still starting or stopped.
        /// </summary>
        public static bool ShouldAutoRecoverRouterOnStartup(
            bool startWithWindows,
            bool usesKernelWinWsEngine,
            ComponentState engineState,
            ComponentState routerState,
            bool routerStartPending) =>
            startWithWindows &&
            !usesKernelWinWsEngine &&
            engineState == ComponentState.Running &&
            (routerState == ComponentState.Stopped || routerStartPending);

        /// <summary>
        /// Boot-time App Router self-heal: if RyanDpiEngine auto-started on Windows boot while ProxiFyreService
        /// is still START_PENDING or stopped (e.g., transient cold-boot race or legacy Delayed-Auto upgrade),
        /// wait for it cleanly or start it automatically without requiring a manual Reinstall / Repair!
        /// </summary>
        public async Task<bool> EnsureRouterRunningIfEngineActiveAsync(RyanDpiSettings settings)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    var engineState = ServiceControlHelper.QueryServiceState(EngineServiceName);
                    var routerState = ServiceControlHelper.QueryServiceState(RouterServiceName);
                    var routerPending = ServiceControlHelper.IsServiceStartPending(RouterServiceName);

                    if (!ShouldAutoRecoverRouterOnStartup(
                        settings.StartWithWindows,
                        settings.UsesKernelWinWsEngine,
                        engineState,
                        routerState,
                        routerPending))
                    {
                        return false;
                    }

                    if (routerPending)
                    {
                        LogService.Info("[Startup Self-Heal] ProxiFyreService is currently starting (START_PENDING) — waiting for boot startup to complete...");
                        if (await WaitForServiceRunningAsync(RouterServiceName, 8000))
                        {
                            LogService.Info("[Startup Self-Heal] ProxiFyreService reached RUNNING state cleanly.");
                            return true;
                        }
                    }

                    LogService.Info("[Startup Self-Heal] RyanDpiEngine is active on boot but App Router (ProxiFyreService) is stopped — starting App Router automatically...");

                    if (ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.Running)
                    {
                        ServiceControlHelper.StartService(NdisDriverServiceName, 12000);
                        await WaitForServiceRunningAsync(NdisDriverServiceName, 4000);
                    }

                    await WaitForLocalSocksPortAsync(settings.ActiveLocalEnginePort, settings.UsesBuiltInUsqueService ? 10000 : 4000);

                    var (polChecked, polOk, _) = CheckProxiFyreInstallLocationPolicy(ActiveProxiFyreExe);
                    if (polChecked && !polOk)
                    {
                        InstallHealthService.EnsureProxiFyreFolderProtectedNative(ActiveProxiFyreDir);
                    }

                    EnsureProxiFyreServiceConfigured(settings.StartWithWindows);

                    var (startedOk, startErr) = ServiceControlHelper.StartService(RouterServiceName, 16000);
                    bool running = startedOk || await WaitForServiceRunningAsync(RouterServiceName, 5000);
                    if (!running)
                    {
                        LogService.Warn($"[Startup Self-Heal] Direct ProxiFyreService start failed (Win32 error {startErr}) — refreshing config & re-registering router service...");
                        PrepareProxiFyreConfig(settings);
                        running = await InstallAndStartRouterServiceAsync(settings);
                    }

                    if (running)
                    {
                        await ConfigureFirewallRulesAsync(settings);
                        NativeDnsFlush.Flush();
                        LogService.Info("[Startup Self-Heal] App Router (ProxiFyreService) auto-started and verified RUNNING.");
                    }
                    else
                    {
                        LogService.Warn("[Startup Self-Heal] Automatic App Router start did not reach RUNNING state.");
                    }

                    return running;
                }
                catch (Exception ex)
                {
                    LogService.Warn($"[Startup Self-Heal] Non-fatal router auto-start warning: {ex.Message}");
                    return false;
                }
            });
        }

        public async Task<OperationResult> ApplySettingsAndRestartAsync(RyanDpiSettings settings)
        {
            try
            {
                LogService.Info("Applying updated RyanDPI settings...");
                settings.Save();

                var status = await GetStatusAsync();
                if (status.EngineState == ComponentState.NotInstalled &&
                    status.RouterState == ComponentState.NotInstalled)
                {
                    return new OperationResult
                    {
                        Success = true,
                        Message = LocalizationService.T("Msg_SettingsSavedNotInstalled")
                    };
                }

                // Perform all blocking service & config operations off the UI thread
                await Task.Run(async () =>
                {
                    StopInSessionWinWs(releaseWinDivert: false);
                    ServiceControlHelper.StopService(RouterServiceName);
                    ServiceControlHelper.StopService(EngineServiceName);
                    KillEngineProcesses(includeDnsCrypt: false);

                    await StageEngineAndConfigAsync(settings);

                    if (settings.UsesKernelWinWsEngine && !settings.StartWithWindows)
                    {
                        // In-session WinWS mode requires zero Windows Service registration!
                        ServiceControlHelper.StopAndDeleteService(EngineServiceName);
                        return;
                    }

                    var nativeBinPath = BuildNativeEngineBinPath(settings);
                    var displayName = settings.UsesKernelWinWsEngine
                        ? "RyanDPI Russia TSPU Engine (Kernel WinWS)"
                        : settings.UsesBuiltInUsqueService
                            ? "RyanDPI Geo-Unblock Engine (US MASQUE)"
                            : "RyanDPI Engine";
                    var description = settings.UsesKernelWinWsEngine
                        ? "RyanDPI kernel-level Russia TSPU bypass engine (Screen Share Safe + Harmony Mode)."
                        : settings.UsesBuiltInUsqueService
                            ? "RyanDPI Discord-only zero-game-lag US TCP+UDP Geo-Unblock split-tunnel engine."
                            : "RyanDPI local full-speed DPI bypass engine.";

                    if (ServiceControlHelper.QueryServiceState(EngineServiceName) == ComponentState.NotInstalled)
                    {
                        await InstallAndStartEngineServiceAsync(settings);
                        ServiceControlHelper.StopService(EngineServiceName);
                    }
                    else
                    {
                        var (okCfg, errCfg) = ServiceControlHelper.CreateOrUpdateServiceNative(
                            EngineServiceName, displayName, description, nativeBinPath,
                            autoStart: settings.StartWithWindows);
                        LogService.Info($"Updated RyanDPI service natively for {settings.Region} (WinWS={settings.UsesKernelWinWsEngine}, autoStart={settings.StartWithWindows}, ok={okCfg}, err={errCfg}).");
                    }

                    if (!settings.UsesKernelWinWsEngine)
                    {
                        EnsureProxiFyreServiceConfigured(settings.StartWithWindows);
                    }
                });

                // If switching to KeepSystemDns or turning ON PreserveExistingSecureDns while a snapshot exists, restore cleanly first!
                if (settings.DnsMode == DnsProtectionMode.KeepSystemDns &&
                    (status.DnsProxyState != ComponentState.NotInstalled || _dnsService.HasPendingDnsSnapshot()))
                {
                    LogService.Info("Switching to KeepSystemDns — restoring original Windows DNS & Secure DNS snapshot...");
                    await _dnsService.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: true);
                }
                else
                {
                    var bundledDnsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "dnscrypt-proxy");
                    await _dnsService.ApplyDnsModeDetailedAsync(settings.DnsMode, bundledDnsDir, settings.PreserveExistingSecureDns);
                }

                // Refresh firewall rules natively ONLY for non-WinWS modes (Kernel WinWS needs zero firewall rules!)
                if (!settings.UsesKernelWinWsEngine)
                {
                    await ConfigureFirewallRulesAsync(settings);
                }
                RemoveNetworkWatchTask();

                // Restart engine & router cleanly
                return await StartAsync(settings);
            }
            catch (Exception ex)
            {
                LogService.Error($"Applying settings failed: {ex.Message}");
                return new OperationResult { Success = false, Message = LocalizationService.Tf("Msg_SettingsApplyFailed", ex.Message) };
            }
        }

        /// <summary>
        /// Automatically refreshes staged engine binaries, ProxiFyre config, ACLs, and firewall rules
        /// after an auto-update when RyanDPI services are already installed on the PC.
        /// </summary>
        public async Task<OperationResult> RefreshEngineAfterUpdateAsync(RyanDpiSettings settings)
        {
            try
            {
                var status = await GetStatusAsync();
                bool hasOldV200Service = status.DetectedLegacyServices.Contains("RyanDPI", StringComparer.OrdinalIgnoreCase);
                if (!status.IsInstalled && !hasOldV200Service)
                {
                    return new OperationResult { Success = true, Message = string.Empty };
                }

                bool wasRunning = status.IsFullyActive || status.IsPartiallyRunning || hasOldV200Service;
                LogService.Info($"Refreshing RyanDPI background services after update (wasRunning={wasRunning}, legacyV200={hasOldV200Service})...");

                await Task.Run(() =>
                {
                    ServiceControlHelper.StopService(RouterServiceName);
                    ServiceControlHelper.StopService(EngineServiceName);
                    if (hasOldV200Service)
                    {
                        ServiceControlHelper.StopAndDeleteService("RyanDPI");
                    }
                });

                var stageOk = await StageEngineAndConfigAsync(settings);
                if (!stageOk)
                {
                    return new OperationResult
                    {
                        Success = false,
                        Message = LocalizationService.T("Update_BgRefreshFail")
                    };
                }

                if (settings.DnsMode == DnsProtectionMode.EncryptedDnsProxy)
                {
                    var bundledDnsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "dnscrypt-proxy");
                    await _dnsService.ApplyDnsModeDetailedAsync(settings.DnsMode, bundledDnsDir, settings.PreserveExistingSecureDns);
                }

                if (!settings.UsesKernelWinWsEngine)
                {
                    await ConfigureFirewallRulesAsync(settings);
                }
                RemoveNetworkWatchTask();

                if (hasOldV200Service || status.EngineState == ComponentState.NotInstalled || (!settings.UsesKernelWinWsEngine && status.RouterState == ComponentState.NotInstalled))
                {
                    var engineOk = await InstallAndStartEngineServiceAsync(settings);
                    var routerOk = settings.UsesKernelWinWsEngine
                        ? engineOk
                        : (engineOk && await InstallAndStartRouterServiceAsync(settings));
                    if (!wasRunning)
                    {
                        await StopAsync();
                    }
                    return new OperationResult
                    {
                        Success = routerOk,
                        Message = routerOk
                            ? LocalizationService.T("Update_BgRefreshOk")
                            : LocalizationService.T("Update_BgRefreshRestartFail")
                    };
                }

                await Task.Run(() =>
                {
                    var nativeBinPath = BuildNativeEngineBinPath(settings);
                    var displayName = settings.UsesKernelWinWsEngine
                        ? "RyanDPI Russia TSPU Engine (Kernel WinWS)"
                        : settings.UsesBuiltInUsqueService
                            ? "RyanDPI Geo-Unblock Engine (US MASQUE)"
                            : "RyanDPI Engine";
                    ServiceControlHelper.CreateOrUpdateServiceNative(
                        EngineServiceName, displayName, "RyanDPI local DPI bypass engine.", nativeBinPath,
                        autoStart: settings.StartWithWindows);
                    if (!settings.UsesKernelWinWsEngine)
                    {
                        EnsureProxiFyreServiceConfigured(settings.StartWithWindows);
                    }
                });

                if (wasRunning)
                {
                    return await StartAsync(settings);
                }

                return new OperationResult { Success = true, Message = LocalizationService.T("Update_BgRefreshPaused") };
            }
            catch (Exception ex)
            {
                LogService.Error($"Post-update engine refresh failed: {ex.Message}");
                return new OperationResult { Success = false, Message = ex.Message };
            }
        }

        /// <summary>
        /// Stops and removes ONLY RyanPrivacy's OWN Windows services (never touches external third-party tools!).
        /// </summary>
        public async Task<OperationResult> CleanupOwnServicesAsync(bool includeCurrentRyanDpi = false)
        {
            return await Task.Run(() =>
            {
                try
                {
                    LogService.Info("Stopping & unregistering RyanPrivacy's own services cleanly (external tools untouched)...");

                    if (includeCurrentRyanDpi)
                    {
                        RemoveNetworkWatchTask();
                        ServiceControlHelper.StopAndDeleteService(RouterServiceName);
                        ServiceControlHelper.StopAndDeleteService(EngineServiceName);
                    }

                    int removedCount = 0;
                    foreach (var svc in OwnLegacyServices)
                    {
                        if (ServiceControlHelper.QueryServiceState(svc) != ComponentState.NotInstalled)
                        {
                            LogService.Info($"Removing own legacy service: {svc}");
                            ServiceControlHelper.StopAndDeleteService(svc);
                            removedCount++;
                        }
                    }

                    var msg = removedCount > 0
                        ? LocalizationService.Tf("Msg_LegacyRemoved", removedCount)
                        : LocalizationService.T("Msg_LegacyNone");
                    return new OperationResult { Success = true, Message = msg };
                }
                catch (Exception ex)
                {
                    LogService.Warn($"Own service cleanup warning: {ex.Message}");
                    return new OperationResult { Success = false, Message = ex.Message };
                }
            });
        }

        /// <summary>
        /// Clean "Stop All RyanPrivacy Services & Clean Uninstall Prep" flow:
        ///   1. Stops & unregisters ONLY RyanPrivacy-owned services (RyanPrivacyVpn, ProxiFyreService, RyanDpiEngine, RyanDPI, dnscrypt-proxy).
        ///   2. Removes any legacy RyanDpiNetworkWatch task natively via COM.
        ///   3. Waits for all RyanPrivacy-owned child processes inside our directories to exit so every handle closes cleanly.
        ///   4. Unloads WinDivert cleanly ONLY if no external tool (zapret/GoodbyeDPI) holds an active handle.
        ///   5. Removes RyanPrivacy Windows Firewall rules via native COM (and clears Kill Switch if stuck).
        ///   6. Restores original Windows DNS + Secure DNS (DoH) snapshot.
        ///   7. Verifies the install/engine folder is unlocked without requiring a reboot.
        /// </summary>
        public async Task<OperationResult> StopAllServicesAndPrepareUninstallAsync()
        {
            try
            {
                LogService.Info("=== Running Stop All RyanPrivacy Services & Clean Uninstall Prep ===");

                await Task.Run(() =>
                {
                    StopInSessionWinWs(releaseWinDivert: false);
                    RemoveNetworkWatchTask();
                    foreach (var ownSvc in new[]
                    {
                        RyanVpnController.VpnServiceName,
                        RouterServiceName,
                        EngineServiceName,
                        "RyanDPI",
                        DnsService.DnsCryptServiceName
                    })
                    {
                        if (ServiceControlHelper.QueryServiceState(ownSvc) != ComponentState.NotInstalled)
                        {
                            LogService.Info($"[UninstallPrep] Stopping & deleting own service '{ownSvc}'...");
                            ServiceControlHelper.StopAndDeleteService(ownSvc, 8000);
                        }
                    }

                    KillEngineProcesses(includeDnsCrypt: true);
                    Thread.Sleep(350);
                    ServiceControlHelper.ReleaseWinDivertDriverIfUnused(ownWinWsStopped: true);

                    RemoveFirewallRules();
                    // Also clear RyanVPN firewall rules & Kill Switch policy natively via COM
                    foreach (var vpnRule in new[]
                    {
                        "RyanPrivacy sing-box Engine",
                        "RyanPrivacy VM LAN Proxy Share",
                        "RyanPrivacy VPN KillSwitch Allow SingBox",
                        "RyanPrivacy VPN KillSwitch Allow LAN",
                        "RyanPrivacy VPN KillSwitch Allow LAN In",
                        "RyanPrivacy VPN KillSwitch Allow TUN",
                        "RyanPrivacy VPN KillSwitch Allow DHCP",
                        "RyanPrivacy VPN KillSwitch Allow DHCP In",
                        "RyanPrivacy VPN KillSwitch Allow WG"
                    })
                    {
                        WindowsFirewallHelper.DeleteRuleByName(vpnRule);
                    }
                    if (WindowsFirewallHelper.IsAnyProfileDefaultOutboundBlocked())
                    {
                        WindowsFirewallHelper.SetDefaultOutboundBlocked(false);
                    }
                });

                var (dnsOk, dnsReport) = await _dnsService.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: true);

                // Verify engine & install directories are unlocked (no lingering child processes holding file handles)
                bool folderUnlocked = await Task.Run(() => VerifyOwnEngineFoldersUnlocked(out var lockedBy));
                var summary = folderUnlocked
                    ? $"All RyanPrivacy services stopped & unregistered, WinDivert handles released, original Windows DNS/DoH restored ({(dnsOk ? "OK" : "check log")}), and install folder verified UNLOCKED (no reboot needed)."
                    : $"Services stopped & unregistered and DNS/DoH restored, but a file handle inside {BundledResDir} is still busy. Close RyanPrivacy and retry.";
                LogService.Info($"[UninstallPrep] {summary} | DNS: {dnsReport.Replace('\n', ' ')}");
                return new OperationResult { Success = true, Message = summary };
            }
            catch (Exception ex)
            {
                LogService.Error($"Uninstall prep failed: {ex.Message}");
                return new OperationResult { Success = false, Message = $"Uninstall prep error: {ex.Message}" };
            }
        }

        private static bool VerifyOwnEngineFoldersUnlocked(out string? lockedFile)
        {
            lockedFile = null;
            foreach (var dir in new[] { BundledResDir, LegacyEngineRootDir, LegacyFallbackProxiFyreRoot })
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var file in Directory.GetFiles(dir, "*.exe", SearchOption.AllDirectories))
                    {
                        try
                        {
                            using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        }
                        catch
                        {
                            lockedFile = file;
                            return false;
                        }
                    }
                }
                catch { }
            }
            return true;
        }

        public async Task<OperationResult> UninstallAllAsync(bool resetDns = true)
        {
            try
            {
                LogService.Info("=== Uninstalling RyanDPI completely ===");

                await StopAllServicesAndPrepareUninstallAsync();
                if (!resetDns)
                {
                    // Already restored above when resetDns=true; no extra work needed
                }

                await Task.Delay(500);

                foreach (var cleanupDir in new[] { RuntimeDataDir, LegacyEngineRootDir, LegacyFallbackProxiFyreRoot })
                {
                    if (Directory.Exists(cleanupDir))
                    {
                        try
                        {
                            Directory.Delete(cleanupDir, recursive: true);
                            LogService.Info($"Removed runtime/legacy directory: {cleanupDir}");
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"Could not fully remove {cleanupDir}: {ex.Message}");
                        }
                    }
                }

                LogService.Info("=== RyanDPI completely uninstalled ===");
                return new OperationResult
                {
                    Success = true,
                    Message = LocalizationService.T("Msg_UninstallSuccess")
                };
            }
            catch (Exception ex)
            {
                LogService.Error($"Uninstall failed: {ex.Message}");
                return new OperationResult { Success = false, Message = LocalizationService.Tf("Msg_UninstallError", ex.Message) };
            }
        }

        public async Task<List<SelfTestCheckResult>> RunSelfTestAsync(RyanDpiSettings? activeSettings = null)
        {
            var settings = activeSettings ?? RyanDpiSettings.Load();
            var results = new List<SelfTestCheckResult>();

            // Strictly read-only conflict notice: inform user if external DPI/VPN tools are ACTIVELY interfering
            var extConflict = ExternalDpiConflictService.DetectConflicts();
            if (extConflict.HasConflicts)
            {
                results.Add(new SelfTestCheckResult
                {
                    Name = "External DPI/VPN Conflict (Read-Only Notice)",
                    Passed = false,
                    StateOverride = SelfTestState.Warning,
                    StatusLabel = "Notice",
                    LatencyMs = 0,
                    Summary = extConflict.BannerMessage
                });
            }

            // 1. Local RyanDPI Engine socket / Kernel WinWS (in-session or service) check
            bool inSessionWinWs = IsInSessionWinWsRunning;
            var engineSvcRunning = inSessionWinWs || await Task.Run(() => ServiceControlHelper.QueryServiceState(EngineServiceName) == ComponentState.Running);
            var routerSvcRunning = await Task.Run(() => ServiceControlHelper.QueryServiceState(RouterServiceName) == ComponentState.Running);
            bool isKernelWinWs = inSessionWinWs || (settings.UsesKernelWinWsEngine && await Task.Run(() =>
            {
                var bp = ServiceControlHelper.QueryServiceBinaryPath(EngineServiceName);
                return bp.Contains("--service-winws", StringComparison.OrdinalIgnoreCase);
            }));

            int probePort = settings.ActiveLocalEnginePort;
            string probeHost = "127.0.0.1";
            if (settings.Region == RegionPreset.Brazil &&
                settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 &&
                TryParseEndpoint(settings.CustomSocksEndpoint, out var cHost, out var cPort))
            {
                probeHost = cHost;
                probePort = cPort;
            }

            var sw = Stopwatch.StartNew();
            var socksAlive = !isKernelWinWs && await ProbeTcpPortAsync(probeHost, probePort, 2000);
            sw.Stop();

            bool enginePassed = isKernelWinWs
                ? engineSvcRunning
                : (engineSvcRunning && routerSvcRunning && socksAlive);
            bool noEngineInstance = isKernelWinWs
                ? !engineSvcRunning
                : (!engineSvcRunning && !routerSvcRunning && !socksAlive);
            string engineSummary = enginePassed
                ? (isKernelWinWs
                    ? $"Russia TSPU Kernel WinWS Active ({RussiaTspuStrategyService.FindPresetOrDefault(settings.ActiveRussiaStrategyId, RussiaDpiEngine.KernelWinWs).Name})"
                    : settings.Region == RegionPreset.Brazil
                        ? LocalizationService.Tf("SelfTest_BrazilEngineActive", $"{probeHost}:{probePort}")
                        : LocalizationService.Tf("SelfTest_LocalEngineActive", probePort))
                : noEngineInstance
                    ? "No running RyanDPI instance found — click Install & Enable first"
                    : (!engineSvcRunning && socksAlive)
                        ? LocalizationService.T("SelfTest_LocalEngineLegacy")
                        : !engineSvcRunning
                            ? LocalizationService.T("SelfTest_LocalEngineStopped")
                            : !routerSvcRunning
                                ? LocalizationService.T("SelfTest_LocalRouterStopped")
                                : LocalizationService.Tf("SelfTest_LocalPortUnreachable", probePort);

            results.Add(new SelfTestCheckResult
            {
                Name = LocalizationService.T("SelfTest_LocalEngine"),
                Passed = enginePassed,
                StateOverride = enginePassed
                    ? SelfTestState.Passed
                    : (noEngineInstance ? SelfTestState.Warning : SelfTestState.Failed),
                StatusLabel = noEngineInstance ? "No Instance" : null,
                LatencyMs = sw.ElapsedMilliseconds,
                Summary = engineSummary
            });

            // Brazil Mode: test Discord Split-Tunnel Exit Country/IP + Discord API through the Discord proxy,
            // plus Direct Game Baseline Ping (proving 0ms game lag!)
            if (settings.Region == RegionPreset.Brazil)
            {
                if (socksAlive)
                {
                    results.Add(await ProbeBrazilExitCountryAsync(probeHost, probePort, settings));
                }
                else
                {
                    results.Add(new SelfTestCheckResult
                    {
                        Name = LocalizationService.T("SelfTest_BrazilExitCheck"),
                        Passed = false,
                        StateOverride = noEngineInstance ? SelfTestState.Warning : SelfTestState.Failed,
                        StatusLabel = noEngineInstance ? "No Instance" : null,
                        LatencyMs = 0,
                        Summary = noEngineInstance
                            ? "No running RyanDPI instance found"
                            : LocalizationService.T("SelfTest_LocalEngineStopped")
                    });
                }

                using var proxyHandler = CreateOptionalSocksHandler(
                    socksAlive ? probeHost : null,
                    probePort,
                    settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 ? settings.CustomSocksUsername : null,
                    settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 ? settings.CustomSocksPassword : null);
                using var proxyHttp = new HttpClient(proxyHandler) { Timeout = TimeSpan.FromSeconds(8) };
                proxyHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanDPI-HealthCheck/{AutoUpdateService.GetCurrentVersionString()}");

                using var directHandler = CreateOptionalSocksHandler(null, 0, null, null);
                using var directHttp = new HttpClient(directHandler) { Timeout = TimeSpan.FromSeconds(6) };
                directHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanDPI-HealthCheck/{AutoUpdateService.GetCurrentVersionString()}");

                var brChecks = await Task.WhenAll(
                    ProbeHttpEndpointAsync(proxyHttp, LocalizationService.T("SelfTest_Discord"), "https://discord.com/api/v10/gateway", HttpMethod.Get, DiscordAppProcesses, "Discord"),
                    ProbeHttpEndpointAsync(proxyHttp, LocalizationService.T("SelfTest_DiscordMedia"), "https://cdn.discordapp.com/", HttpMethod.Head, DiscordAppProcesses, "Discord"),
                    ProbeHttpEndpointAsync(directHttp, LocalizationService.T("SelfTest_DirectGameBaseline"), "https://1.1.1.1/cdn-cgi/trace", HttpMethod.Get));

                results.AddRange(brChecks);
                if (settings.UsesBuiltInUsqueService && results.Any(r => r.EffectiveState == SelfTestState.Failed))
                {
                    LogUsqueTail();
                }
                return results;
            }

            // 2. DNS resolution check for blocked domains (Global / Turkey / Russia)
            sw.Restart();
            bool dnsPassed;
            string dnsInfo;
            try
            {
                var dnsTasks = settings.Region == RegionPreset.Russia
                    ? await Task.WhenAll(
                        DnsResolutionAsync("discord.com"),
                        DnsResolutionAsync("www.youtube.com"),
                        DnsResolutionAsync("www.instagram.com"))
                    : await Task.WhenAll(
                        DnsResolutionAsync("discord.com"),
                        DnsResolutionAsync("clientsettings.roblox.com"),
                        DnsResolutionAsync("www.roblox.com"));
                dnsPassed = dnsTasks[0].Length > 0 && dnsTasks[1].Length > 0 && dnsTasks[2].Length > 0;
                dnsInfo = dnsPassed ? LocalizationService.T("SelfTest_DnsClean") : LocalizationService.T("SelfTest_DnsEmpty");
            }
            catch (Exception ex)
            {
                dnsPassed = false;
                dnsInfo = LocalizationService.Tf("SelfTest_DnsFailed", ex.Message);
            }
            sw.Stop();
            results.Add(new SelfTestCheckResult
            {
                Name = LocalizationService.T("SelfTest_Dns"),
                Passed = dnsPassed,
                LatencyMs = sw.ElapsedMilliseconds,
                Summary = dnsInfo
            });

            // 3. Parallel live HTTPS reachability + warm keep-alive ping tests
            // CRITICAL: RyanPrivacy.exe is excluded from ProxiFyre to prevent loops, so when the local
            // RyanDPI SOCKS5 engine is running we MUST route blocked-target probes through 127.0.0.1:<port>
            // to test the actual DPI bypass path, while Direct Speed Baseline stays on directHttp!
            using var bypassHandler = CreateOptionalSocksHandler(socksAlive ? probeHost : null, socksAlive ? probePort : 0, null, null);
            using var bypassHttp = new HttpClient(bypassHandler)
            {
                Timeout = TimeSpan.FromSeconds(7)
            };
            bypassHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanDPI-HealthCheck/{AutoUpdateService.GetCurrentVersionString()}");

            using var baselineHandler = CreateOptionalSocksHandler(null, 0, null, null);
            using var baselineHttp = new HttpClient(baselineHandler)
            {
                Timeout = TimeSpan.FromSeconds(6)
            };
            baselineHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanDPI-HealthCheck/{AutoUpdateService.GetCurrentVersionString()}");

            var endpoints = settings.Region == RegionPreset.Russia
                ? new (string Name, string Url, HttpMethod WarmMethod, bool UseDirect, string[]? AppProcs, string? AppLabel)[]
                {
                    (LocalizationService.T("SelfTest_Discord"), "https://discord.com/api/v10/gateway", HttpMethod.Get, false, DiscordAppProcesses, "Discord"),
                    (LocalizationService.T("SelfTest_YouTube"), "https://www.youtube.com/", HttpMethod.Head, false, BrowserAppProcesses, "browser"),
                    ("YouTube Video (GGC)", "https://redirector.googlevideo.com/report_mapping", HttpMethod.Get, false, BrowserAppProcesses, "browser"),
                    ("YouTube Thumbnails", "https://i.ytimg.com/generate_204", HttpMethod.Get, false, BrowserAppProcesses, "browser"),
                    (LocalizationService.T("SelfTest_Instagram"), "https://www.instagram.com/", HttpMethod.Head, false, BrowserAppProcesses, "browser"),
                    (LocalizationService.T("SelfTest_RobloxApp"), "https://clientsettings.roblox.com/v2/client-version/WindowsPlayer", HttpMethod.Get, false, RobloxPlayerProcesses, "Roblox"),
                    (LocalizationService.T("SelfTest_DirectBaseline"), "https://1.1.1.1/cdn-cgi/trace", HttpMethod.Get, true, null, null)
                }
                : new (string Name, string Url, HttpMethod WarmMethod, bool UseDirect, string[]? AppProcs, string? AppLabel)[]
                {
                    (LocalizationService.T("SelfTest_Discord"), "https://discord.com/api/v10/gateway", HttpMethod.Get, false, DiscordAppProcesses, "Discord"),
                    (LocalizationService.T("SelfTest_RobloxApp"), "https://clientsettings.roblox.com/v2/client-version/WindowsPlayer", HttpMethod.Get, false, RobloxPlayerProcesses, "Roblox"),
                    (LocalizationService.T("SelfTest_RobloxStudio"), "https://clientsettings.roblox.com/v2/client-version/WindowsStudio64", HttpMethod.Get, false, RobloxStudioProcesses, "Roblox Studio"),
                    (LocalizationService.T("SelfTest_RobloxWeb"), "https://www.roblox.com/", HttpMethod.Head, false, BrowserAppProcesses, "browser"),
                    (LocalizationService.T("SelfTest_Wattpad"), "https://www.wattpad.com/", HttpMethod.Head, false, BrowserAppProcesses, "browser"),
                    (LocalizationService.T("SelfTest_DirectBaseline"), "https://1.1.1.1/cdn-cgi/trace", HttpMethod.Get, true, null, null)
                };

            var endpointChecks = endpoints.Select(ep => ProbeHttpEndpointAsync(
                ep.UseDirect ? baselineHttp : bypassHttp,
                ep.Name,
                ep.Url,
                ep.WarmMethod,
                ep.AppProcs,
                ep.AppLabel));
            results.AddRange(await Task.WhenAll(endpointChecks));
            return results;
        }

        private static readonly string[] DiscordAppProcesses =
        {
            "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment", "DiscordPhoenix", "discord-phoenix", "Vesktop", "ArmCord"
        };

        private static readonly string[] RobloxPlayerProcesses =
        {
            "RobloxPlayerBeta", "RobloxPlayerLauncher", "RobloxPlayer"
        };

        private static readonly string[] RobloxStudioProcesses =
        {
            "RobloxStudioBeta", "RobloxStudioLauncherBeta", "RobloxStudio"
        };

        private static readonly string[] BrowserAppProcesses =
        {
            "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "zen", "yandex", "waterfox", "librewolf"
        };

        public static List<string> FindRunningAppInstances(string[]? processNames)
        {
            var found = new List<string>();
            if (processNames == null || processNames.Length == 0) return found;
            try
            {
                var set = new HashSet<string>(processNames, StringComparer.OrdinalIgnoreCase);
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (set.Contains(p.ProcessName) &&
                            !found.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                        {
                            found.Add(p.ProcessName);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return found;
        }

        private static SocketsHttpHandler CreateOptionalSocksHandler(string? socksHost, int socksPort, string? user, string? pass)
        {
            var h = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(1),
                EnableMultipleHttp2Connections = true
            };
            if (!string.IsNullOrWhiteSpace(socksHost) && socksPort > 0)
            {
                var proxy = new WebProxy($"socks5://{socksHost}:{socksPort}");
                if (!string.IsNullOrWhiteSpace(user))
                {
                    proxy.Credentials = new NetworkCredential(user, pass ?? string.Empty);
                }
                h.UseProxy = true;
                h.Proxy = proxy;
            }
            else
            {
                h.UseProxy = false;
            }
            return h;
        }

        private static async Task<SelfTestCheckResult> ProbeBrazilExitCountryAsync(string host, int port, RyanDpiSettings settings)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var handler = CreateOptionalSocksHandler(
                    host, port,
                    settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 ? settings.CustomSocksUsername : null,
                    settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 ? settings.CustomSocksPassword : null);
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanDPI-HealthCheck/{AutoUpdateService.GetCurrentVersionString()}");

                var trace = await http.GetStringAsync("https://1.1.1.1/cdn-cgi/trace");
                sw.Stop();

                string loc = "??";
                string ip = "";
                foreach (var line in trace.Split('\n'))
                {
                    if (line.StartsWith("loc=")) loc = line[4..].Trim();
                    else if (line.StartsWith("ip=")) ip = line[3..].Trim();
                }

                bool isNonBrazil = !string.Equals(loc, "BR", StringComparison.OrdinalIgnoreCase);
                string summary = isNonBrazil
                    ? LocalizationService.Tf("SelfTest_BrazilExitNonBr", loc, ip)
                    : LocalizationService.Tf("SelfTest_BrazilExitStillBr", ip);

                return new SelfTestCheckResult
                {
                    Name = LocalizationService.T("SelfTest_BrazilExitCheck"),
                    Passed = isNonBrazil,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Summary = summary
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new SelfTestCheckResult
                {
                    Name = LocalizationService.T("SelfTest_BrazilExitCheck"),
                    Passed = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Summary = LocalizationService.Tf("SelfTest_BlockedFmt", ex.Message.Length > 55 ? ex.Message[..55] + "..." : ex.Message)
                };
            }
        }

        private static async Task<SelfTestCheckResult> ProbeHttpEndpointAsync(
            HttpClient http,
            string name,
            string url,
            HttpMethod warmMethod,
            string[]? appProcessNames = null,
            string? appLabel = null)
        {
            var runningApps = FindRunningAppInstances(appProcessNames);
            var coldSw = Stopwatch.StartNew();
            try
            {
                using var coldReq = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                using var coldResp = await http.SendAsync(coldReq, HttpCompletionOption.ResponseHeadersRead);
                coldSw.Stop();
                var coldMs = coldSw.ElapsedMilliseconds;
                var code = (int)coldResp.StatusCode;
                bool ok = code >= 200 && code < 500;

                if (!ok)
                {
                    return BuildSmartUnreachableResult(name, coldMs, LocalizationService.Tf("SelfTest_UnexpectedHttp", code), appProcessNames, appLabel, runningApps);
                }

                if (warmMethod == HttpMethod.Get)
                {
                    try { await coldResp.Content.ReadAsByteArrayAsync(); } catch { }
                }

                long livePingMs = coldMs;
                try
                {
                    var warmSw = Stopwatch.StartNew();
                    using var warmReq = new HttpRequestMessage(warmMethod, url)
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    using var warmResp = await http.SendAsync(warmReq, HttpCompletionOption.ResponseHeadersRead);
                    warmSw.Stop();
                    if ((int)warmResp.StatusCode >= 200 && (int)warmResp.StatusCode < 500)
                    {
                        livePingMs = Math.Min(warmSw.ElapsedMilliseconds, coldMs);
                    }
                }
                catch { }

                var unlockedText = LocalizationService.Tf("SelfTest_UnlockedFmt", code, coldMs);
                if (runningApps.Count > 0)
                {
                    unlockedText += $" • Running ({runningApps[0]})";
                }

                return new SelfTestCheckResult
                {
                    Name = name,
                    Passed = true,
                    StateOverride = SelfTestState.Passed,
                    LatencyMs = livePingMs,
                    Summary = unlockedText
                };
            }
            catch (Exception ex)
            {
                coldSw.Stop();
                var shortErr = ex.InnerException?.Message ?? ex.Message;
                if (shortErr.Length > 60) shortErr = shortErr[..60] + "...";
                return BuildSmartUnreachableResult(name, coldSw.ElapsedMilliseconds, shortErr, appProcessNames, appLabel, runningApps);
            }
        }

        public static SelfTestCheckResult BuildSmartUnreachableResult(
            string name,
            long latencyMs,
            string shortErr,
            string[]? appProcessNames,
            string? appLabel,
            List<string> runningApps)
        {
            // Smart app-instance awareness:
            // - If this target is tied to an app and NO running instance is found -> Yellow "No Instance" (warning, not error!)
            // - If the target app IS currently running and a connection still cannot be made -> Red "Blocked" (real active problem!)
            if (appProcessNames != null && appProcessNames.Length > 0)
            {
                if (runningApps.Count == 0)
                {
                    var targetName = string.IsNullOrWhiteSpace(appLabel) ? name : appLabel;
                    return new SelfTestCheckResult
                    {
                        Name = name,
                        Passed = false,
                        StateOverride = SelfTestState.Warning,
                        StatusLabel = "No Instance",
                        LatencyMs = latencyMs,
                        Summary = $"No running {targetName} instance found — connection unreachable"
                    };
                }

                return new SelfTestCheckResult
                {
                    Name = name,
                    Passed = false,
                    StateOverride = SelfTestState.Failed,
                    StatusLabel = "Blocked",
                    LatencyMs = latencyMs,
                    Summary = $"App running ({string.Join(", ", runningApps)}) but connection failed — {shortErr}"
                };
            }

            return new SelfTestCheckResult
            {
                Name = name,
                Passed = false,
                StateOverride = SelfTestState.Failed,
                LatencyMs = latencyMs,
                Summary = LocalizationService.Tf("SelfTest_BlockedFmt", shortErr)
            };
        }

        public static bool TryParseEndpoint(string? raw, out string host, out int port)
        {
            host = string.Empty;
            port = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var cleaned = raw.Trim()
                .Replace("socks5://", "", StringComparison.OrdinalIgnoreCase)
                .Replace("socks5h://", "", StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');

            int lastColon = cleaned.LastIndexOf(':');
            if (lastColon <= 0 || lastColon >= cleaned.Length - 1) return false;

            var h = cleaned[..lastColon].Trim().Trim('[', ']');
            var pStr = cleaned[(lastColon + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(h) || !int.TryParse(pStr, out var p) || p < 1 || p > 65535)
                return false;

            host = h;
            port = p;
            return true;
        }

        private async Task<(bool Ok, bool NeedsReboot)> EnsurePrerequisitesAsync(bool forceRepairVc = false)
        {
            return await Task.Run(() =>
            {
                var prereqDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Prerequisites");
                bool needsReboot = false;

                // 1. Windows Packet Filter (NDISRD)
                var ndisState = ServiceControlHelper.QueryServiceState(NdisDriverServiceName);
                if (ndisState == ComponentState.NotInstalled)
                {
                    var msiPath = Path.Combine(prereqDir, "Windows.Packet.Filter.3.6.1.1.x64.msi");
                    if (!File.Exists(msiPath))
                    {
                        LogService.Error($"Missing prerequisite: {msiPath}");
                        return (false, false);
                    }

                    LogService.Info("Installing Windows Packet Filter 3.6.1.1 (NDISRD driver)...");
                    var res = CommandRunner.RunArgs("msiexec.exe", new[] { "/i", msiPath, "/quiet", "/norestart" }, 120000);
                    LogService.Info($"Windows Packet Filter MSI exit code: {res.ExitCode}");
                    if (res.ExitCode == 3010)
                    {
                        needsReboot = true;
                    }
                    else if (res.ExitCode != 0 && res.ExitCode != 1638)
                    {
                        LogService.Error($"Windows Packet Filter install failed: {res.CombinedOutput}");
                        return (false, false);
                    }
                }
                else
                {
                    LogService.Info("Windows Packet Filter driver (NDISRD) is already installed.");
                }

                // Try starting NDISRD immediately via native Win32 SCM so a reboot is usually unnecessary
                if (ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.Running)
                {
                    var (ndisOk, ndisErr) = ServiceControlHelper.StartService(NdisDriverServiceName, 15000);
                    LogService.Info($"NDISRD driver native start ok={ndisOk}, err={ndisErr}");
                    if (ServiceControlHelper.QueryServiceState(NdisDriverServiceName) != ComponentState.Running)
                    {
                        needsReboot = true;
                    }
                }

                // 2. VC++ 2015-2022 x64 Redistributable (verified via LoadLibraryEx on all 4 DLLs ProxiFyre preloads)
                if (forceRepairVc || !IsVcRedistX64Installed())
                {
                    var vcPath = Path.Combine(prereqDir, "VC_redist.x64.exe");
                    if (File.Exists(vcPath))
                    {
                        var args = forceRepairVc ? "/repair /quiet /norestart" : "/install /quiet /norestart";
                        LogService.Info(forceRepairVc
                            ? "Repairing Visual C++ x64 Redistributable..."
                            : "Installing Visual C++ x64 Redistributable...");
                        var res = CommandRunner.Run(vcPath, args, 120000);
                        LogService.Info($"VC_redist.x64 ({(forceRepairVc ? "repair" : "install")}) exit code: {res.ExitCode}");
                        if (res.ExitCode == 3010) needsReboot = true;

                        // If /repair failed (e.g. older version or not registered), fall back to /install
                        if (forceRepairVc && !IsVcRedistX64Installed())
                        {
                            var res2 = CommandRunner.Run(vcPath, "/install /quiet /norestart", 120000);
                            LogService.Info($"VC_redist.x64 (install fallback) exit code: {res2.ExitCode}");
                            if (res2.ExitCode == 3010) needsReboot = true;
                        }
                    }
                    else
                    {
                        LogService.Warn($"VC_redist.x64.exe not found at {vcPath}; continuing.");
                    }
                }
                else
                {
                    LogService.Info("Visual C++ x64 Redistributable is already installed.");
                }

                return (true, needsReboot);
            });
        }

        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        private static readonly string[] RequiredVcRedistDlls =
        {
            "MSVCP140.dll",
            "MSVCP140_ATOMIC_WAIT.dll",
            "VCRUNTIME140.dll",
            "VCRUNTIME140_1.dll"
        };

        private static List<string> GetMissingVcRedistDlls()
        {
            var broken = new List<string>();
            try
            {
                var sysDir = Environment.SystemDirectory;
                foreach (var dll in RequiredVcRedistDlls)
                {
                    var fullPath = Path.Combine(sysDir, dll);
                    if (!File.Exists(fullPath))
                    {
                        broken.Add($"{dll}:missing");
                        continue;
                    }

                    // Match ProxiFyre's exact NativeDependencyLoader check: actually load the x64 DLL from System32
                    var handle = LoadLibraryExW(fullPath, IntPtr.Zero, LOAD_LIBRARY_SEARCH_SYSTEM32);
                    if (handle == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        broken.Add($"{dll}:LoadErr={err}");
                    }
                    else
                    {
                        FreeLibrary(handle);
                    }
                }
            }
            catch (Exception ex)
            {
                broken.Add($"checkErr:{ex.Message}");
            }
            return broken;
        }

        private static int GetDotNetFramework4Release()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full");
                var rel = key?.GetValue("Release");
                return rel is int i ? i : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsVcRedistX64Installed()
        {
            try
            {
                // ProxiFyre 2.6.1 explicitly preloads all 4 x64 VC++ 2019+/2022 runtime DLLs from System32.
                // Older VC++ 2015/2017 installs set Registry Installed=1 without MSVCP140_ATOMIC_WAIT.dll,
                // and corrupt/32-bit DLLs dropped into System32 fail LoadLibraryEx even though the file exists!
                if (GetMissingVcRedistDlls().Count > 0)
                {
                    return false;
                }

                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
                var installed = key?.GetValue("Installed");
                return installed is int i && i == 1;
            }
            catch
            {
                return false;
            }
        }

        private static (bool Checked, bool IsProtected, string Reason) CheckProxiFyreInstallLocationPolicy(string proxiFyreExePath)
        {
            return InstallHealthService.CheckProxiFyrePolicyExact(proxiFyreExePath);
        }

        private static bool AreProxiFyreFilesIntact()
        {
            var dir = ActiveProxiFyreDir;
            var cfg = ActiveProxiFyreConfig;
            if (!Directory.Exists(dir) || !File.Exists(cfg))
                return false;

            foreach (var fileName in ProxiFyreAllowedFiles)
            {
                if (!File.Exists(Path.Combine(dir, fileName)))
                    return false;
            }

            // Ensure no unexpected PE/manifest files exist that would trip ProxiFyre's security policy
            foreach (var existing in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(existing);
                if (!ProxiFyreAllowedFiles.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    !name.Equals("app-config.json", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool PrepareProxiFyreConfig(RyanDpiSettings settings)
        {
            try
            {
                if (!Directory.Exists(EngineProxiFyreDir) || !File.Exists(EngineProxiFyreExe))
                {
                    LogService.Error($"Bundled ProxiFyre directory missing: {EngineProxiFyreDir}");
                    return false;
                }

                ServiceControlHelper.StopService(RouterServiceName);
                WriteProxiFyreConfigToDir(settings, EngineProxiFyreDir);

                // Auto-protect res\proxifyre via pure native .NET DirectorySecurity (strips inherited CREATOR OWNER S-1-3-0;
                // ZERO icacls.exe / takeown.exe / touches C:\ or Program Files!) so ProxiFyre 2.6.1 starts cleanly on first try!
                var (polChecked, isProtected, reason) = CheckProxiFyreInstallLocationPolicy(EngineProxiFyreExe);
                if (polChecked && !isProtected)
                {
                    LogService.Info($"[ProxiFyre Policy] Auto-fixing folder protection natively ({reason})...");
                    var (fixedOk, fixDetail) = InstallHealthService.EnsureProxiFyreFolderProtectedNative(EngineProxiFyreDir);
                    LogService.Info($"[ProxiFyre Policy] Native protection result: ok={fixedOk} ({fixDetail})");
                }

                return File.Exists(EngineProxiFyreExe) && File.Exists(EngineProxiFyreConfig);
            }
            catch (Exception ex)
            {
                LogService.Error($"Failed to write ProxiFyre configuration: {ex.Message}");
                return false;
            }
        }

        private static bool EnsureProxiFyreServiceConfigured(bool autoStart = false)
        {
            if (ServiceControlHelper.QueryServiceState(RouterServiceName) == ComponentState.NotInstalled)
            {
                return false;
            }

            var (ok, err) = ServiceControlHelper.CreateOrUpdateServiceNative(
                RouterServiceName,
                displayName: "RyanDPI Router (ProxiFyre)",
                description: "RyanDPI system-wide transparent application router.",
                binPath: $"\"{ActiveProxiFyreExe}\"",
                autoStart: autoStart,
                delayedAutoStart: ServiceControlHelper.ComputeProxiFyreDelayedAutoStart(autoStart),
                dependencies: RouterServiceDependencies);
            if (!ok)
            {
                LogService.Warn($"Could not update {RouterServiceName} service config natively (Win32 error {err}).");
            }
            return ok;
        }

        public static bool IsSystemDriveRootPolicyFailure(string? reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return false;
            var rootDrive = (Path.GetPathRoot(EngineProxiFyreExe) ?? @"C:\").TrimEnd('\\') + @"\";
            return reason.Contains($"'{rootDrive}'", StringComparison.OrdinalIgnoreCase);
        }

        private static string? DetectRootAclPolicyFailure(string proxiFyreExePath)
        {
            var (polChecked, polOk, polReason) = CheckProxiFyreInstallLocationPolicy(proxiFyreExePath);
            if (polChecked && !polOk && IsSystemDriveRootPolicyFailure(polReason))
            {
                return polReason;
            }
            return null;
        }

        private static string CollapseWhitespace(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return string.Join(" ", text.Replace("\r", " ").Replace("\n", " ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        private static void LogProxiFyreFailureDiagnostics(CommandResult? startResult)
        {
            try
            {
                var ndisState = ServiceControlHelper.QueryServiceState(NdisDriverServiceName);
                var engState = ServiceControlHelper.QueryServiceState(EngineServiceName);
                var rtrState = ServiceControlHelper.QueryServiceState(RouterServiceName);
                var missingVc = GetMissingVcRedistDlls();
                var net4Release = GetDotNetFramework4Release();
                LogService.Warn(
                    $"ProxiFyre diagnostics: NDISRD={ndisState}, {EngineServiceName}={engState}, {RouterServiceName}={rtrState}, " +
                    $"NetFx4Release={net4Release} (need>=461808), BrokenVcDlls=[{(missingVc.Count == 0 ? "none" : string.Join(",", missingVc))}], ActiveDir={ActiveProxiFyreDir}");

                // Read-only ProxiFyre policy & binary path diagnostics (ZERO icacls.exe / sc.exe spawns!)
                if (File.Exists(ActiveProxiFyreExe))
                {
                    var (polChecked, polOk, polReason) = CheckProxiFyreInstallLocationPolicy(ActiveProxiFyreExe);
                    LogService.Warn($"[ProxiFyre Policy] checked={polChecked}, isProtected={polOk}, reason={(string.IsNullOrEmpty(polReason) ? "<none>" : polReason)}");
                }

                if (startResult.HasValue && (startResult.Value.ExitCode != 0 || !string.IsNullOrWhiteSpace(startResult.Value.CombinedOutput)))
                {
                    LogService.Warn($"[ProxiFyre start] err={startResult.Value.ExitCode}: {CollapseWhitespace(startResult.Value.CombinedOutput)}");
                }

                var binPath = ServiceControlHelper.QueryServiceBinaryPath(RouterServiceName);
                if (!string.IsNullOrWhiteSpace(binPath))
                {
                    LogService.Warn($"[ProxiFyre binPath] {binPath}");
                }

                // Read latest ProxiFyre NLog output (if ProxiFyre reached managed initialization)
                var pfLogsDir = Path.Combine(ActiveProxiFyreDir, "logs");
                if (Directory.Exists(pfLogsDir))
                {
                    var newestLog = new DirectoryInfo(pfLogsDir)
                        .GetFiles("*.log")
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (newestLog != null)
                    {
                        var tail = File.ReadAllLines(newestLog.FullName)
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .TakeLast(10)
                            .ToList();
                        if (tail.Count > 0)
                        {
                            LogService.Warn($"[ProxiFyre log: {newestLog.Name}]");
                            foreach (var line in tail)
                            {
                                LogService.Warn($"  {line.Trim()}");
                            }
                        }
                    }
                    else
                    {
                        LogService.Warn($"[ProxiFyre log] No .log files found in {pfLogsDir}.");
                    }
                }
                else
                {
                    LogService.Warn($"[ProxiFyre log] Logs folder {pfLogsDir} does not exist (ProxiFyre exited before NLog init).");
                }

                // Capture recent System / Application Event Log errors natively via EventLogReader (zero PowerShell!)
                var cutoff = DateTime.UtcNow.AddMinutes(-3);
                var recentMatches = new List<(DateTime Time, string Line)>();
                foreach (var logName in new[] { "System", "Application" })
                {
                    try
                    {
                        var xpath = "*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[timediff(@SystemTime) <= 180000]]]";
                        var query = new EventLogQuery(logName, PathType.LogName, xpath) { ReverseDirection = true };
                        using var reader = new EventLogReader(query);
                        int scanned = 0;
                        while (scanned++ < 25)
                        {
                            using var rec = reader.ReadEvent();
                            if (rec == null) break;
                            var msg = CollapseWhitespace(rec.FormatDescription() ?? string.Empty);
                            var prov = rec.ProviderName ?? string.Empty;
                            bool match =
                                msg.Contains("ProxiFyre", StringComparison.OrdinalIgnoreCase) ||
                                msg.Contains("NDISRD", StringComparison.OrdinalIgnoreCase) ||
                                msg.Contains("RyanDpi", StringComparison.OrdinalIgnoreCase) ||
                                msg.Contains("socksify", StringComparison.OrdinalIgnoreCase) ||
                                msg.Contains("VCRUNTIME", StringComparison.OrdinalIgnoreCase) ||
                                prov.Contains("ProxiFyre", StringComparison.OrdinalIgnoreCase) ||
                                prov.Contains(".NET Runtime", StringComparison.OrdinalIgnoreCase) ||
                                prov.Contains("Application Error", StringComparison.OrdinalIgnoreCase);
                            if (!match) continue;
                            if (msg.Length > 240) msg = msg[..240] + "...";
                            recentMatches.Add((rec.TimeCreated ?? cutoff, $"[{logName}/{prov} #{rec.Id}] {msg}"));
                        }
                    }
                    catch { }
                }
                foreach (var item in recentMatches.OrderByDescending(x => x.Time).Take(4))
                {
                    LogService.Warn($"[EventLog] {item.Line}");
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"Could not collect ProxiFyre diagnostics: {ex.Message}");
            }
        }

        private async Task<bool> StageEngineAndConfigAsync(RyanDpiSettings settings)
        {
            return await Task.Run(() =>
            {
                try
                {
                    // ZERO runtime binary copying! All official bundled binaries execute directly IN-PLACE
                    // from {app}\res\...; only tiny text/JSON config files are written at runtime.
                    Directory.CreateDirectory(RuntimeDataDir);

                    if (settings.UsesKernelWinWsEngine)
                    {
                        if (!File.Exists(EngineWinWsExe))
                        {
                            LogService.Error($"Bundled Russia TSPU Kernel WinWS binary not found: {EngineWinWsExe}");
                            return false;
                        }

                        var ruPreset = RussiaTspuStrategyService.FindPresetOrDefault(settings.ActiveRussiaStrategyId, RussiaDpiEngine.KernelWinWs);
                        var wsArgs = RussiaTspuStrategyService.BuildWinWsArguments(ruPreset, EngineWinWsDir, settings);
                        File.WriteAllLines(EngineWinWsArgsFile, wsArgs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                        LogService.Info($"Prepared Russia TSPU Kernel WinWS config (in-place {EngineWinWsExe}, strategy='{ruPreset.Name}') -> {EngineWinWsArgsFile}");
                        return File.Exists(EngineWinWsExe) && File.Exists(EngineWinWsArgsFile);
                    }

                    if (!File.Exists(EngineCiadpiExe))
                    {
                        LogService.Error($"Bundled engine binary not found: {EngineCiadpiExe}");
                        return false;
                    }

                    if (!File.Exists(EngineProxiFyreExe))
                    {
                        LogService.Error($"Bundled ProxiFyre binary not found: {EngineProxiFyreExe}");
                        return false;
                    }

                    if (settings.UsesBuiltInUsqueService)
                    {
                        Directory.CreateDirectory(EnginePsiphonDataDir);
                        if (!File.Exists(EnginePsiphonExe) || !File.Exists(EnginePsiphonUsqueExe))
                        {
                            LogService.Error("Bundled Brazil US Geo-Tunnel binaries missing under res\\psiphon or res\\usque.");
                            return false;
                        }
                    }

                    var pfReady = PrepareProxiFyreConfig(settings);
                    LogService.Info($"Prepared RyanDPI config in-place (engine={BundledResDir}, ProxiFyre={ActiveProxiFyreDir}, zero binary copy).");
                    return pfReady;
                }
                catch (Exception ex)
                {
                    LogService.Error($"Failed to prepare engine configuration: {ex.Message}");
                    return false;
                }
            });
        }

        public static string BuildProxiFyreConfigJson(RyanDpiSettings settings)
        {
            // CRITICAL loop-prevention exclusions:
            // Exclude exact Windows service names AND executable names/paths so neither ciadpi,
            // usque (Brazil WARP MASQUE), ProxiFyre, nor dnscrypt-proxy can ever loop back.
            var excludes = new List<string>
            {
                EngineServiceName,
                "ciadpi",
                "ciadpi.exe",
                EngineCiadpiExe,
                "psiphon-tunnel-core",
                "psiphon-tunnel-core.exe",
                EnginePsiphonExe,
                EnginePsiphonUsqueExe,
                "usque",
                "usque.exe",
                EngineUsqueExe,
                OwnHostExe,
                RouterServiceName,
                "ProxiFyre",
                "ProxiFyre.exe",
                EngineProxiFyreExe,
                DnsService.DnsCryptServiceName,
                "dnscrypt-proxy.exe",
                EngineDnsCryptExe,
                "System",
                // Third-party VPN & RyanPrivacy / VM coexistence exclusions
                "RyanPrivacy",
                "RyanPrivacy.exe",
                "sing-box",
                "sing-box.exe",
                "ProtonVPN",
                "ProtonVPNService",
                "ProtonVPN.Client",
                "ProtonVPN.WireGuardService",
                "wireguard",
                "wg",
                "openvpn",
                "warp-svc",
                "mullvad-daemon",
                "nordvpn-service",
                "tailscaled",
                "Tailscale",
                "zerotier-one_x64"
            };

            if (settings.VmVpnHarmonyMode)
            {
                // Phase 3 VM / VPN Harmony Mode: never intercept hypervisor NAT/bridged traffic or local RyanVPN bridge
                foreach (var vmProc in new[]
                {
                    "vmware", "vmware-vmx", "vmnat", "vmnetdhcp",
                    "VirtualBox", "VirtualBoxVM", "VBoxHeadless", "VBoxNetNAT",
                    "vmwp", "qemu-system-x86_64"
                })
                {
                    if (!excludes.Contains(vmProc, StringComparer.OrdinalIgnoreCase))
                        excludes.Add(vmProc);
                }
            }

            foreach (var userApp in settings.ExcludedApps)
            {
                var trimmed = userApp?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) &&
                    !excludes.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    excludes.Add(trimmed);
                }
            }

            var rules = new List<ProxiFyreRuleDto>();

            if (settings.Region == RegionPreset.Brazil)
            {
                // Brazil ANPD Discord Screen-Share / Video Split Tunnel (includes Discord Phoenix Rust client!):
                // Routes ONLY Discord (+ optional browsers for Discord Web) through the Geo-Unblock
                // SOCKS5 tunnel, leaving 100% of games (Valorant, CS2, Roblox, Steam, etc.) completely
                // direct at 0ms extra ping!
                var brApps = DiscordCompatibilityService.BuildProxiFyreDiscordAppMatchers(includeUpdaters: true);
                if (settings.BrazilIncludeBrowsers)
                {
                    brApps.AddRange(new[] { "chrome", "msedge", "firefox", "brave", "opera" });
                }

                string endpoint = $"127.0.0.1:{RyanDpiSettings.UsqueSocksPort}";
                string? user = null;
                string? pass = null;

                if (settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5 &&
                    TryParseEndpoint(settings.CustomSocksEndpoint, out var customHost, out var customPort))
                {
                    endpoint = $"{customHost}:{customPort}";
                    if (!string.IsNullOrWhiteSpace(settings.CustomSocksUsername))
                    {
                        user = settings.CustomSocksUsername.Trim();
                        pass = settings.CustomSocksPassword ?? string.Empty;
                    }
                }

                // Built-in Psiphon US -> Cloudflare WARP MASQUE HTTP/2 chain supports FULL TCP + UDP + IPv4 + IPv6
                // exiting in the United States (loc=US, warp=on): 100% of Discord API, Gateway, QUIC, Voice UDP &
                // 1080p60 Go Live Video WebRTC UDP exit cleanly from the US with ZERO Brazil IP leaks!
                bool routeUdp = settings.BrazilIncludeUdp;

                rules.Add(new ProxiFyreRuleDto
                {
                    AppNames = brApps,
                    Socks5ProxyEndpoint = endpoint,
                    Username = user,
                    Password = pass,
                    SupportedProtocols = routeUdp
                        ? new List<string> { "TCP", "UDP" }
                        : new List<string> { "TCP" },
                    // Intercept BOTH IPv4 and IPv6 (US WARP MASQUE natively serves dual-stack loc=US IPv4 + IPv6!)
                    SupportedAddressFamilies = new List<string> { "IPv4", "IPv6" }
                });
            }
            else
            {
                // CRITICAL (v3.2.2 Russia fix + v4.0.0 Discord Black Screen Share & Phoenix fix):
                // 1. NEVER intercept UDP on catch-all appNames=[""]!
                // 2. When DiscordScreenShareSafeMode is ON (default), keep Discord WebRTC video UDP (50000-65535)
                //    OUT of ciadpi's UDP proxy/fake-packet path so outgoing & incoming Go Live video never turns black!
                //    Discord & Discord Phoenix TCP (API, Gateway, CDN, Updates) still get clean RFC TLS SNI bypass!
                if (settings.TunnelUdp && !settings.DiscordScreenShareSafeMode)
                {
                    rules.Add(new ProxiFyreRuleDto
                    {
                        AppNames = DiscordCompatibilityService.BuildProxiFyreDiscordAppMatchers(includeUpdaters: false),
                        Socks5ProxyEndpoint = $"127.0.0.1:{RyanDpiSettings.DefaultSocksPort}",
                        SupportedProtocols = new List<string> { "TCP", "UDP" },
                        SupportedAddressFamilies = new List<string> { "IPv4" }
                    });
                }

                rules.Add(new ProxiFyreRuleDto
                {
                    // Empty string "" is ProxiFyre 2.x's global catch-all matcher:
                    // unlocks EVERY app (Discord, Discord Phoenix, Roblox Studio, Roblox Player, YouTube, browsers, etc.) over TCP!
                    AppNames = new List<string> { "" },
                    Socks5ProxyEndpoint = $"127.0.0.1:{RyanDpiSettings.DefaultSocksPort}",
                    SupportedProtocols = new List<string> { "TCP" },
                    SupportedAddressFamilies = new List<string> { "IPv4" }
                });
            }

            var configObj = new ProxiFyreConfigDto
            {
                LogLevel = "Error",
                BypassLan = settings.BypassLan || settings.VmVpnHarmonyMode,
                Proxies = rules,
                Excludes = excludes
            };

            return JsonSerializer.Serialize(configObj, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });
        }

        private static void WriteProxiFyreConfig(RyanDpiSettings settings)
        {
            WriteProxiFyreConfigToDir(settings, ActiveProxiFyreDir);
        }

        private static void WriteProxiFyreConfigToDir(RyanDpiSettings settings, string targetDir, bool logInfo = true)
        {
            var json = BuildProxiFyreConfigJson(settings);
            Directory.CreateDirectory(targetDir);
            var cfgPath = Path.Combine(targetDir, "app-config.json");
            if (File.Exists(cfgPath))
            {
                try { File.SetAttributes(cfgPath, FileAttributes.Normal); } catch { }
            }
            File.WriteAllText(cfgPath, json);
            if (!logInfo) return;

            if (settings.Region == RegionPreset.Brazil)
            {
                var ep = settings.BrazilTunnel == BrazilTunnelMode.CustomSocks5
                    ? settings.CustomSocksEndpoint
                    : $"127.0.0.1:{RyanDpiSettings.UsqueSocksPort} (US WARP MASQUE over Psiphon US)";
                LogService.Info($"Wrote Brazil Discord-Only Split-Tunnel ProxiFyre config (Endpoint={ep}, UDP={settings.BrazilIncludeUdp}, Browsers={settings.BrazilIncludeBrowsers}, Games=100% Direct).");
            }
            else
            {
                LogService.Info($"Wrote system-wide ProxiFyre config (Region={settings.Region}, UDP={settings.TunnelUdp}, BypassLan={settings.BypassLan}, UserExcludes={settings.ExcludedApps.Count}).");
            }
        }

        private static void KillEngineProcesses(bool includeDnsCrypt)
        {
            // SAFETY: Only stop processes whose executable lives inside RyanPrivacy's OWN install/legacy folders,
            // so we NEVER terminate a user's external zapret / winws / ByeDPI / GoodbyeDPI installation!
            var names = includeDnsCrypt
                ? new[] { "ProxiFyre", "ciadpi", "winws", "dnscrypt-proxy", "psiphon-tunnel-core", "usque" }
                : new[] { "ProxiFyre", "ciadpi", "winws", "psiphon-tunnel-core", "usque" };

            foreach (var procName in names)
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        string path = string.Empty;
                        try { path = p.MainModule?.FileName ?? string.Empty; } catch { }
                        bool ownedByUs =
                            path.StartsWith(AppBaseDir, StringComparison.OrdinalIgnoreCase) ||
                            path.StartsWith(LegacyEngineRootDir, StringComparison.OrdinalIgnoreCase) ||
                            path.StartsWith(LegacyFallbackProxiFyreRoot, StringComparison.OrdinalIgnoreCase);
                        if (!ownedByUs) continue;
                        p.Kill();
                        p.WaitForExit(2500);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }

            // Also stop any lingering legacy engine\*\RyanPrivacy.exe host process (never our own GUI PID)
            int selfPid = Environment.ProcessId;
            foreach (var hostProcName in new[] { "RyanPrivacy", "RyanDPI" })
            {
                foreach (var p in Process.GetProcessesByName(hostProcName))
                {
                    try
                    {
                        if (p.Id == selfPid) continue;
                        var path = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path) &&
                            path.StartsWith(LegacyEngineRootDir, StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            p.WaitForExit(2500);
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
        }

        private async Task<bool> InstallAndStartEngineServiceAsync(RyanDpiSettings settings)
        {
            return await Task.Run(async () =>
            {
                StopInSessionWinWs(releaseWinDivert: false);
                ServiceControlHelper.StopAndDeleteService(EngineServiceName);

                // Russia TSPU Kernel WinWS default (StartWithWindows == false):
                // Run bundled res\winws\winws.exe directly in-session (zero CreateServiceW, zero self-wrapper, zero orphan services!)
                if (settings.UsesKernelWinWsEngine && !settings.StartWithWindows)
                {
                    return StartInSessionWinWs(settings);
                }

                int expectedPort;
                string displayName;
                string description;

                if (settings.UsesKernelWinWsEngine)
                {
                    if (!File.Exists(EngineWinWsExe) || !File.Exists(EngineWinWsArgsFile))
                    {
                        LogService.Error("Russia TSPU Kernel WinWS binaries (res\\winws\\winws.exe) are missing.");
                        return false;
                    }

                    expectedPort = 0; // Kernel WinDivert mode — no local SOCKS5 port
                    displayName = "RyanDPI Russia TSPU Engine (Kernel WinWS)";
                    description = "RyanDPI kernel-level Russia TSPU bypass engine (Screen Share Safe + Harmony Mode).";
                }
                else if (settings.UsesBuiltInUsqueService)
                {
                    if (!File.Exists(EnginePsiphonExe) || !File.Exists(EnginePsiphonUsqueExe))
                    {
                        LogService.Error("Built-in Brazil US Geo-Tunnel binaries (psiphon-tunnel-core.exe / usque.exe) are missing.");
                        return false;
                    }

                    expectedPort = RyanDpiSettings.UsqueSocksPort;
                    displayName = "RyanDPI Geo-Unblock Engine (US MASQUE)";
                    description = "RyanDPI Discord-only zero-game-lag US TCP+UDP Geo-Unblock split-tunnel engine.";
                }
                else
                {
                    expectedPort = RyanDpiSettings.DefaultSocksPort;
                    displayName = "RyanDPI Engine";
                    description = "RyanDPI local full-speed DPI bypass engine.";
                }

                var nativeBinPath = BuildNativeEngineBinPath(settings);
                LogService.Info($"Registering {EngineServiceName} service natively ({settings.Region}, start={(settings.StartWithWindows ? "AUTO" : "DEMAND")})...");
                var (created, createErr) = ServiceControlHelper.CreateOrUpdateServiceNative(
                    EngineServiceName,
                    displayName: displayName,
                    description: description,
                    binPath: nativeBinPath,
                    autoStart: settings.StartWithWindows);

                if (!created)
                {
                    LogService.Error($"Failed to register {EngineServiceName} service natively (Win32 error {createErr}).");
                    return false;
                }

                var (startedOk, startErr) = ServiceControlHelper.StartService(EngineServiceName, 12000);
                LogService.Info($"{EngineServiceName} native start ok={startedOk}, err={startErr}");

                var svcRunning = startedOk || await WaitForServiceRunningAsync(EngineServiceName, 8000);
                if (settings.UsesKernelWinWsEngine)
                {
                    LogService.Info($"Russia Kernel WinWS engine running={svcRunning}");
                    return svcRunning;
                }

                var portUp = svcRunning && await WaitForLocalSocksPortAsync(expectedPort, settings.UsesBuiltInUsqueService ? 18000 : 5000);
                if (portUp && settings.UsesBuiltInUsqueService)
                {
                    var tunnelReady = await WaitForUsqueTunnelReadyAsync(expectedPort, 28000);
                    if (!tunnelReady)
                    {
                        LogService.Warn("Brazil US WARP MASQUE handshake still finalizing after 28s (will keep auto-rotating US/CA/EU regions).");
                        LogUsqueTail();
                    }
                }
                LogService.Info($"Engine service running={svcRunning}, local SOCKS5 127.0.0.1:{expectedPort} ready={portUp}");
                return portUp;
            });
        }

        private async Task<bool> InstallAndStartRouterServiceAsync(RyanDpiSettings? settings = null)
        {
            return await Task.Run(async () =>
            {
                ServiceControlHelper.StopAndDeleteService(RouterServiceName);
                bool autoStart = settings?.StartWithWindows ?? RyanDpiSettings.Load().StartWithWindows;

                // Ensure res\proxifyre passes ProxiFyre 2.6.1's exact policy natively before starting
                var (pChecked, pOk, _) = CheckProxiFyreInstallLocationPolicy(ActiveProxiFyreExe);
                if (pChecked && !pOk)
                {
                    InstallHealthService.EnsureProxiFyreFolderProtectedNative(ActiveProxiFyreDir);
                }

                bool delayedAuto = ServiceControlHelper.ComputeProxiFyreDelayedAutoStart(autoStart);
                LogService.Info($"Registering {RouterServiceName} natively (start={(autoStart ? (delayedAuto ? "DELAYED-AUTO" : "AUTO") : "DEMAND")}, bin={ActiveProxiFyreExe}, depends on {string.Join(" + ", RouterServiceDependencies)})...");
                var (created, createErr) = ServiceControlHelper.CreateOrUpdateServiceNative(
                    RouterServiceName,
                    displayName: "RyanDPI Router (ProxiFyre)",
                    description: "RyanDPI system-wide transparent application router.",
                    binPath: $"\"{ActiveProxiFyreExe}\"",
                    autoStart: autoStart,
                    delayedAutoStart: delayedAuto,
                    dependencies: RouterServiceDependencies);

                if (!created)
                {
                    LogService.Error($"Failed to create {RouterServiceName} natively (Win32 error {createErr}).");
                    return false;
                }

                var (startedOk, startErr) = ServiceControlHelper.StartService(RouterServiceName, 16000);
                LogService.Info($"{RouterServiceName} native start ok={startedOk}, err={startErr}");

                var running = startedOk || await WaitForServiceRunningAsync(RouterServiceName, 6000);
                if (!running)
                {
                    var diagRes = new CommandResult(startErr, string.Empty, $"Win32 error {startErr}");
                    LogService.Error($"{RouterServiceName} failed to reach RUNNING state (Win32 error {startErr}).");
                    LogProxiFyreFailureDiagnostics(diagRes);
                }
                return running;
            });
        }

        private static async Task<bool> WaitForServiceRunningAsync(string serviceName, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (ServiceControlHelper.QueryServiceState(serviceName) == ComponentState.Running)
                {
                    return true;
                }
                await Task.Delay(250);
            }
            return false;
        }

        private const string QuicBlockRuleName = "RyanDPI Block QUIC UDP-443";
        private const string VmHarmonyWgRuleName = "RyanPrivacy VM-VPN Harmony WireGuard UDP";

        private static List<string> DiscoverQuicFallbackTargetExecutables()
        {
            var found = new List<string>();
            void AddIfExists(string path)
            {
                if (File.Exists(path) && !found.Contains(path, StringComparer.OrdinalIgnoreCase))
                    found.Add(path);
            }

            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // 1. Installed Discord & Discord Phoenix clients (forces HTTP/3 QUIC REST API POST/CDN onto TCP/443 -> ProxiFyre -> ciadpi
            //    while keeping WebRTC Voice & Go Live Video UDP 50000-65535 100% direct & unblocked!)
            foreach (var channel in new[] { "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment", "DiscordPhoenix" })
            {
                var root = Path.Combine(local, channel);
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var appDir in Directory.GetDirectories(root, "app-*"))
                    {
                        AddIfExists(Path.Combine(appDir, $"{channel}.exe"));
                        AddIfExists(Path.Combine(appDir, "Discord.exe"));
                        AddIfExists(Path.Combine(appDir, "discord-phoenix.exe"));
                    }
                    AddIfExists(Path.Combine(root, $"{channel}.exe"));
                    AddIfExists(Path.Combine(root, "discord-phoenix.exe"));
                }
                catch { }
            }

            // 2. Installed browsers (forces YouTube, Roblox Web & Discord Web from blocked QUIC UDP/443 onto TCP/443 -> ProxiFyre -> ciadpi)
            foreach (var c in new[]
            {
                Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf, @"Mozilla Firefox\firefox.exe"),
                Path.Combine(pf86, @"Mozilla Firefox\firefox.exe"),
                Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(local, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(local, @"Programs\Opera\opera.exe"),
                Path.Combine(local, @"Programs\Opera GX\opera.exe"),
                Path.Combine(local, @"Vivaldi\Application\vivaldi.exe"),
                Path.Combine(local, @"Yandex\YandexBrowser\Application\browser.exe")
            })
            {
                AddIfExists(c);
            }

            return found;
        }

        private static void ApplyQuicFallbackRule(RyanDpiSettings? settings)
        {
            // Kernel WinWS handles QUIC UDP/443 directly via WinDivert — zero Windows Firewall mutations needed!
            if (settings != null && settings.UsesKernelWinWsEngine)
            {
                return;
            }

            // Diff-based QUIC (UDP/443) -> TCP/443 fallback for Turkey / Global / Russia-ByeDPI modes:
            // Ensures Discord REST API (POST /messages) and browsers never bypass TCP-only ProxiFyre over ISP-dropped QUIC UDP/443,
            // while keeping Discord Voice & Go Live Video (UDP 50000-65535), games, and WireGuard (UDP 51820) 100% untouched!
            if (settings != null && settings.Region != RegionPreset.Brazil)
            {
                if (!WindowsFirewallHelper.HasRule(QuicBlockRuleName))
                {
                    var targets = DiscoverQuicFallbackTargetExecutables();
                    int added = 0;
                    foreach (var exe in targets)
                    {
                        if (WindowsFirewallHelper.AddOrReplaceRule(
                            QuicBlockRuleName, outbound: true, allow: false,
                            protocol: WindowsFirewallHelper.ProtoUdp,
                            programPath: exe, remotePorts: "443",
                            deleteExistingFirst: false))
                        {
                            added++;
                        }
                    }
                    if (added > 0)
                    {
                        LogService.Info($"Enabled QUIC (UDP/443) -> TCP/443 fallback natively on {added} Discord/browser executable(s) (WebRTC UDP 50000-65535 & WireGuard untouched).");
                    }
                }
            }

            // Diff-based native COM rule check: avoid mutating Windows Firewall repeatedly when already configured
            if (settings == null || settings.VmVpnHarmonyMode)
            {
                if (!WindowsFirewallHelper.HasRule(VmHarmonyWgRuleName))
                {
                    var ports = new HashSet<int> { 51820 };
                    var profilesDir = Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "profiles");
                    foreach (var (_, port) in WireGuardConfigParser.DiscoverLocalProfileEndpoints(profilesDir))
                    {
                        if (port > 0 && port <= 65535) ports.Add(port);
                    }
                    var portCsv = string.Join(",", ports.OrderBy(p => p));
                    WindowsFirewallHelper.AddOrReplaceRule(
                        VmHarmonyWgRuleName, outbound: true, allow: true,
                        protocol: WindowsFirewallHelper.ProtoUdp, remotePorts: portCsv);
                    LogService.Info($"VM/VPN Harmony Mode active (native COM): WireGuard UDP port(s) [{portCsv}] allowed.");
                }
            }
        }

        private static void RemoveQuicBlockRule()
        {
            WindowsFirewallHelper.DeleteRuleByName(QuicBlockRuleName);
            WindowsFirewallHelper.DeleteRuleByName(VmHarmonyWgRuleName);
        }

        private static async Task ConfigureFirewallRulesAsync(RyanDpiSettings? settings = null)
        {
            // Kernel WinWS requires ZERO Windows Firewall modifications!
            if (settings != null && settings.UsesKernelWinWsEngine)
            {
                return;
            }

            await Task.Run(() =>
            {
                // Clean diff-based TCP-In / UDP-In / Out allow rules ONLY for the active mode's binaries + DNSCrypt
                // (required when Windows Firewall default inbound policy is Block so loopback 127.0.0.1:1080 & :53 never drop!)
                var needed = new List<(string Name, string Program)>();
                if (settings?.UsesBuiltInUsqueService == true)
                {
                    needed.Add(("RyanDPI Geo US", EnginePsiphonExe));
                    needed.Add(("RyanDPI Geo US MASQUE", EnginePsiphonUsqueExe));
                    // CRITICAL: RyanPrivacy.exe hosts UsqueSocks5Bridge (127.0.0.1:1082 TCP+UDP) & PsiphonTcpForwarder (127.0.0.1:1085)!
                    needed.Add(("RyanDPI Geo US Host", OwnHostExe));
                    needed.Add(("RyanDPI Router", ActiveProxiFyreExe));
                }
                else
                {
                    needed.Add(("RyanDPI Engine", EngineCiadpiExe));
                    needed.Add(("RyanDPI Router", ActiveProxiFyreExe));
                }
                if (settings == null || settings.DnsMode == DnsProtectionMode.EncryptedDnsProxy)
                {
                    needed.Add(("RyanDPI Encrypted DNS", EngineDnsCryptExe));
                }

                int added = 0;
                foreach (var (name, prog) in needed)
                {
                    if (!File.Exists(prog)) continue;
                    if (!WindowsFirewallHelper.HasRule($"{name} TCP-In"))
                    {
                        WindowsFirewallHelper.AddOrReplaceRule($"{name} TCP-In", outbound: false, allow: true, protocol: WindowsFirewallHelper.ProtoTcp, programPath: prog, deleteExistingFirst: false);
                        added++;
                    }
                    if (!WindowsFirewallHelper.HasRule($"{name} UDP-In"))
                    {
                        WindowsFirewallHelper.AddOrReplaceRule($"{name} UDP-In", outbound: false, allow: true, protocol: WindowsFirewallHelper.ProtoUdp, programPath: prog, deleteExistingFirst: false);
                        added++;
                    }
                    if (!WindowsFirewallHelper.HasRule($"{name} Out"))
                    {
                        WindowsFirewallHelper.AddOrReplaceRule($"{name} Out", outbound: true, allow: true, protocol: WindowsFirewallHelper.ProtoAny, programPath: prog, deleteExistingFirst: false);
                        added++;
                    }
                }

                ApplyQuicFallbackRule(settings);
                if (added > 0)
                {
                    LogService.Info($"Configured {added} Windows Firewall allow rule(s) natively (TCP-In/UDP-In/Out).");
                }
            });
        }

        private static void RemoveFirewallRules()
        {
            var names = new[]
            {
                "RyanDPI Engine TCP-In", "RyanDPI Engine UDP-In", "RyanDPI Engine In", "RyanDPI Engine Out",
                "RyanDPI WinWS TCP-In", "RyanDPI WinWS UDP-In", "RyanDPI WinWS Out",
                "RyanDPI WinWS Host TCP-In", "RyanDPI WinWS Host UDP-In", "RyanDPI WinWS Host Out",
                "RyanDPI Geo US TCP-In", "RyanDPI Geo US UDP-In", "RyanDPI Geo US In", "RyanDPI Geo US Out",
                "RyanDPI Geo US MASQUE TCP-In", "RyanDPI Geo US MASQUE UDP-In", "RyanDPI Geo US MASQUE In", "RyanDPI Geo US MASQUE Out",
                "RyanDPI Geo US Host TCP-In", "RyanDPI Geo US Host UDP-In", "RyanDPI Geo US Host In", "RyanDPI Geo US Host Out",
                "RyanDPI Geo Engine TCP-In", "RyanDPI Geo Engine UDP-In", "RyanDPI Geo Engine In", "RyanDPI Geo Engine Out",
                "RyanDPI Geo Bridge TCP-In", "RyanDPI Geo Bridge UDP-In", "RyanDPI Geo Bridge In", "RyanDPI Geo Bridge Out",
                "RyanDPI Router TCP-In", "RyanDPI Router UDP-In", "RyanDPI Router In", "RyanDPI Router Out",
                "RyanDPI Encrypted DNS TCP-In", "RyanDPI Encrypted DNS UDP-In", "RyanDPI Encrypted DNS In", "RyanDPI Encrypted DNS Out",
                QuicBlockRuleName,
                VmHarmonyWgRuleName,
                "ProxiFyre Inbound", "ProxiFyre Outbound",
                "ByeDPI ciadpi Inbound", "ByeDPI ciadpi Outbound"
            };

            foreach (var name in names)
            {
                WindowsFirewallHelper.DeleteRuleByName(name);
            }
        }

        private static void RemoveNetworkWatchTask()
        {
            NativeTaskSchedulerCleanup.DeleteOwnLegacyTask(NetworkWatchTaskName);
            try
            {
                if (File.Exists(EngineNetworkWatchScript)) File.Delete(EngineNetworkWatchScript);
                if (File.Exists(EngineLastNetworkStateFile)) File.Delete(EngineLastNetworkStateFile);
            }
            catch
            {
                // Non-fatal
            }
        }

        public static bool IsDiscordRunning()
        {
            foreach (var name in DiscordCompatibilityService.CanonicalDiscordProcessNames)
            {
                try
                {
                    var procs = Process.GetProcessesByName(name);
                    bool any = procs.Length > 0;
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                    if (any) return true;
                }
                catch { }
            }
            return false;
        }

        private static async Task<bool> WaitForUsqueTunnelReadyAsync(int bridgePort, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (await ProbeSocks5TcpConnectAsync("127.0.0.1", bridgePort, "1.1.1.1", 443, 2500))
                {
                    LogService.Info($"Brazil US Geo-Tunnel end-to-end SOCKS5 verified ready in {sw.ElapsedMilliseconds} ms.");
                    return true;
                }
                await Task.Delay(750);
            }
            return false;
        }

        private static async Task<bool> ProbeSocks5TcpConnectAsync(string proxyHost, int proxyPort, string targetIpv4, int targetPort, int timeoutMs)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                await tcp.ConnectAsync(proxyHost, proxyPort, cts.Token);
                var ns = tcp.GetStream();
                await ns.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token);
                var greet = new byte[2];
                int n = await ns.ReadAsync(greet, cts.Token);
                if (n < 2 || greet[0] != 0x05 || greet[1] != 0x00) return false;

                var ipBytes = IPAddress.Parse(targetIpv4).GetAddressBytes();
                var req = new byte[10];
                req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x01;
                Buffer.BlockCopy(ipBytes, 0, req, 4, 4);
                req[8] = (byte)(targetPort >> 8);
                req[9] = (byte)(targetPort & 0xFF);
                await ns.WriteAsync(req, cts.Token);

                var rep = new byte[10];
                int r = await ns.ReadAsync(rep, cts.Token);
                return r >= 2 && rep[0] == 0x05 && rep[1] == 0x00;
            }
            catch
            {
                return false;
            }
        }

        private static void LogUsqueTail()
        {
            try
            {
                var psiphonLog = Path.Combine(EnginePsiphonDataDir, "psiphon.log");
                var usqueLog = Path.Combine(Path.GetDirectoryName(EngineUsqueConfig) ?? RuntimeDataDir, "usque.log");
                var logPath = File.Exists(psiphonLog) ? psiphonLog : usqueLog;
                if (!File.Exists(logPath)) return;
                var tail = File.ReadAllLines(logPath).Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(10).ToList();
                if (tail.Count == 0) return;
                LogService.Warn($"[{Path.GetFileName(logPath)} tail]");
                foreach (var line in tail)
                {
                    LogService.Warn($"  {line.Trim()}");
                }
            }
            catch { }
        }

        private static async Task<bool> WaitForLocalSocksPortAsync(int port, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (await ProbeTcpPortAsync("127.0.0.1", port, 500))
                {
                    return true;
                }
                await Task.Delay(250);
            }
            return false;
        }

        private static async Task<bool> ProbeTcpPortAsync(string host, int port, int timeoutMs)
        {
            try
            {
                using var client = new TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                await client.ConnectAsync(host, port, cts.Token);
                return client.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static async Task<IPAddress[]> DnsResolutionAsync(string host)
        {
            using var cts = new CancellationTokenSource(4000);
            return await System.Net.Dns.GetHostAddressesAsync(host, cts.Token);
        }

        private sealed class ProxiFyreConfigDto
        {
            [JsonPropertyName("logLevel")]
            public string LogLevel { get; set; } = "Error";

            [JsonPropertyName("bypassLan")]
            public bool BypassLan { get; set; } = true;

            [JsonPropertyName("proxies")]
            public List<ProxiFyreRuleDto> Proxies { get; set; } = new();

            [JsonPropertyName("excludes")]
            public List<string> Excludes { get; set; } = new();
        }

        private sealed class ProxiFyreRuleDto
        {
            [JsonPropertyName("appNames")]
            public List<string> AppNames { get; set; } = new();

            [JsonPropertyName("socks5ProxyEndpoint")]
            public string Socks5ProxyEndpoint { get; set; } = string.Empty;

            [JsonPropertyName("username")]
            public string? Username { get; set; }

            [JsonPropertyName("password")]
            public string? Password { get; set; }

            [JsonPropertyName("supportedProtocols")]
            public List<string> SupportedProtocols { get; set; } = new();

            [JsonPropertyName("supportedAddressFamilies")]
            public List<string>? SupportedAddressFamilies { get; set; }
        }
    }
}
