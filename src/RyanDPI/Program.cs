using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using RyanDPI.Models;
using RyanDPI.Services;

namespace RyanDPI
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Pure headless Windows Service entry points BEFORE touching WPF/XAML/DirectX/Fonts.
            // Guarantees instant, zero-crash startup in Windows Session 0 (LocalSystem).
            if (args.Length >= 1 && args[0].Equals("--service-psiphon", StringComparison.OrdinalIgnoreCase))
            {
                // Supports both 5-arg v3.2.2 form (--service-psiphon <psiphonExe> <usqueExe> <dataDir> <port>)
                // and legacy 4-arg v3.2.1 form (--service-psiphon <psiphonExe> <dataDir> <port>).
                string psiphonExe = args.Length >= 2 ? args[1] : RyanDpiEngineService.EnginePsiphonExe;
                string usqueExe;
                string dataDir;
                int port;
                if (args.Length >= 5)
                {
                    usqueExe = args[2];
                    dataDir = args[3];
                    port = int.TryParse(args[4], out var p5) ? p5 : RyanDpiSettings.UsqueSocksPort;
                }
                else
                {
                    usqueExe = RyanDpiEngineService.EnginePsiphonUsqueExe;
                    dataDir = args.Length >= 3 ? args[2] : RyanDpiEngineService.EnginePsiphonDir;
                    port = (args.Length >= 4 && int.TryParse(args[3], out var p4)) ? p4 : RyanDpiSettings.UsqueSocksPort;
                }
                return WindowsServiceHost.RunPsiphonService(psiphonExe, usqueExe, dataDir, port);
            }

            if (args.Length >= 1 && args[0].Equals("--service-usque", StringComparison.OrdinalIgnoreCase))
            {
                var usqueExe = args.Length >= 2 ? args[1] : RyanDpiEngineService.EngineUsqueExe;
                var usqueCfg = args.Length >= 3 ? args[2] : RyanDpiEngineService.EngineUsqueConfig;
                int port = (args.Length >= 4 && int.TryParse(args[3], out var p)) ? p : RyanDpiSettings.UsqueSocksPort;
                return WindowsServiceHost.RunUsqueService(usqueExe, usqueCfg, port);
            }

            // Headless Kernel WinWS (WinDivert) Russia TSPU service mode (Session 0 LocalSystem)
            if (args.Length >= 1 && args[0].Equals("--service-winws", StringComparison.OrdinalIgnoreCase))
            {
                var winwsExe = args.Length >= 2 ? args[1] : RyanDpiEngineService.EngineWinWsExe;
                var argsFile = args.Length >= 3 ? args[2] : RyanDpiEngineService.EngineWinWsArgsFile;
                return WindowsServiceHost.RunWinWsService(winwsExe, argsFile);
            }

            // Non-destructive DNS & Windows Secure DNS (DoH) snapshot restore (invoked by uninstaller or recovery)
            if (args.Length >= 1 && args[0].Equals("--restore-dns-snapshot", StringComparison.OrdinalIgnoreCase))
            {
                LogService.Initialize();
                var dns = new DnsService(RyanDpiEngineService.EngineRootDir);
                var (ok, report) = dns.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: true).GetAwaiter().GetResult();
                LogService.Info($"[CLI RestoreDnsSnapshot] ok={ok}: {report}");
                return ok ? 0 : 1;
            }

            // Clean uninstall prep (stops & unregisters ONLY RyanPrivacy-owned services, releases WinDivert, removes own firewall rules, restores DNS/DoH)
            if (args.Length >= 1 && args[0].Equals("--uninstall-prep", StringComparison.OrdinalIgnoreCase))
            {
                LogService.Initialize();
                var engine = new RyanDpiEngineService();
                var res = engine.StopAllServicesAndPrepareUninstallAsync().GetAwaiter().GetResult();
                LogService.Info($"[CLI UninstallPrep] ok={res.Success}: {res.Message}");
                return res.Success ? 0 : 1;
            }

            // Pure native C# portable ZIP self-updater (eliminates hidden powershell.exe -ExecutionPolicy Bypass!)
            if (args.Length >= 5 && args[0].Equals("--apply-portable-update", StringComparison.OrdinalIgnoreCase))
            {
                int parentPid = int.TryParse(args[1], out var p) ? p : 0;
                return RunNativePortableUpdate(parentPid, args[2], args[3], args[4]);
            }

            // Headless 24/7 Always-On RyanVPN Windows Service (Session 0 LocalSystem — survives GUI close, lock, sleep & reboot)
            if (args.Length >= 1 && args[0].Equals("--service-vpn", StringComparison.OrdinalIgnoreCase))
            {
                string dataDir = args.Length >= 2 ? args[1] : RyanDpiSettings.RyanPrivacyDataDirectory;
                return WindowsServiceHost.RunVpnService(dataDir);
            }

            // Headless Userspace Smart Firefox Bridge mode (Mode C ONLY: 127.0.0.1:25344, ZERO admin/TUN/DPI touch!)
            if (args.Length >= 1 && args[0].Equals("--bridge-daemon", StringComparison.OrdinalIgnoreCase))
            {
                return RunHeadlessSmartBridge();
            }

            // Headless Full/Split-Tunnel RyanVPN daemon (works even when VM is locked/headless!)
            if (args.Length >= 1 && args[0].Equals("--vpn-daemon", StringComparison.OrdinalIgnoreCase))
            {
                string? profileOverride = args.Length >= 2 ? args[1] : null;
                return RunHeadlessVpnDaemon(profileOverride);
            }

            // Headless Host RyanDPI install/repair + 5-point Discord/Phoenix diagnostics (elevated CLI)
            if (args.Length >= 1 && args[0].Equals("--repair-dpi", StringComparison.OrdinalIgnoreCase))
            {
                string? reportPath = args.Length >= 2 ? args[1] : null;
                return RunHeadlessRepairDpi(reportPath);
            }

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }

        private static int RunHeadlessVpnDaemon(string? profileOverride)
        {
            LogService.Initialize();
            using var vpn = new RyanDPI.Vpn.RyanVpnController();
            vpn.UiVisible = false;
            vpn.Store.LoadAndDiscover();

            var profileId = string.IsNullOrWhiteSpace(profileOverride)
                ? vpn.Store.Settings.SelectedProfileId
                : profileOverride;

            var exitEvent = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; exitEvent.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                vpn.EmergencyStopAllSync();
                exitEvent.Set();
            };

            var (ok, msg) = vpn.StartTunAsync(profileId).GetAwaiter().GetResult();
            LogService.Info($"[VpnDaemon] StartTunAsync ok={ok}: {msg}");
            if (!ok) return 1;

            exitEvent.Wait();
            vpn.EmergencyStopAllSync();
            return 0;
        }

        private static int RunHeadlessSmartBridge()
        {
            LogService.Initialize();
            var dpiSettings = RyanDpiSettings.Load();
            using var vpn = new RyanDPI.Vpn.RyanVpnController(bridgeOnlyNoFirewall: true);
            vpn.UiVisible = false;
            vpn.Store.LoadAndDiscover();

            var exitEvent = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; exitEvent.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                vpn.EmergencyStopAllSync();
                exitEvent.Set();
            };

            var (ok, msg) = vpn.StartSmartFirefoxBridgeAsync(dpiSettings).GetAwaiter().GetResult();
            LogService.Info($"[BridgeDaemon] Start result ok={ok}: {msg}");
            if (!ok) return 1;

            exitEvent.Wait();
            vpn.EmergencyStopAllSync();
            return 0;
        }

        private static int RunHeadlessRepairDpi(string? reportPath)
        {
            LogService.Initialize();
            var lines = new System.Collections.Generic.List<string>();
            try
            {
                var settings = RyanDpiSettings.Load();
                settings.VmVpnHarmonyMode = true;
                settings.DiscordScreenShareSafeMode = true;
                settings.Save();

                var engine = new RyanDpiEngineService();
                var res = engine.InstallAndEnableAsync(settings).GetAwaiter().GetResult();
                var st = engine.GetStatusAsync().GetAwaiter().GetResult();

                lines.Add($"REPAIR_OK={res.Success}");
                lines.Add($"REPAIR_MSG={res.Message}");
                lines.Add($"DPI_ACTIVE={st.IsFullyActive}");
                lines.Add($"DPI_ENGINE={st.EngineState}");
                lines.Add($"DPI_ROUTER={st.RouterState}");
                lines.Add($"DPI_DNS={st.DnsProxyState}");
                lines.Add($"HARMONY_MODE={settings.VmVpnHarmonyMode}");
                lines.Add($"DISCORD_SAFE_MODE={settings.DiscordScreenShareSafeMode}");

                var diag = DiscordCompatibilityService.RunDiscordScreenShareDiagnosticAsync(settings).GetAwaiter().GetResult();
                foreach (var item in diag)
                {
                    lines.Add($"DISCORD_DIAG|{(item.Passed ? "PASS" : "FAIL")}|{item.Name}|{item.LatencyMs}ms|{item.Detail}");
                }

                if (!string.IsNullOrWhiteSpace(reportPath))
                {
                    System.IO.File.WriteAllLines(reportPath, lines, System.Text.Encoding.UTF8);
                }
                return res.Success ? 0 : 1;
            }
            catch (Exception ex)
            {
                lines.Add($"REPAIR_OK=False");
                lines.Add($"REPAIR_ERR={ex.Message}");
                if (!string.IsNullOrWhiteSpace(reportPath))
                {
                    try { System.IO.File.WriteAllLines(reportPath, lines, System.Text.Encoding.UTF8); } catch { }
                }
                return 1;
            }
        }

        private static int RunNativePortableUpdate(int parentPid, string zipPath, string targetDir, string newVersion)
        {
            LogService.Initialize();
            try
            {
                if (parentPid > 0)
                {
                    try
                    {
                        using var parent = Process.GetProcessById(parentPid);
                        parent.WaitForExit(15000);
                    }
                    catch { }
                }

                bool vpnWasRunning = ServiceControlHelper.QueryServiceState(Vpn.RyanVpnController.VpnServiceName) == ComponentState.Running;
                if (vpnWasRunning)
                {
                    ServiceControlHelper.StopService(Vpn.RyanVpnController.VpnServiceName, 8000);
                }

                Thread.Sleep(600);
                var stageDir = Path.Combine(Path.GetTempPath(), "RyanPrivacy-PortableStage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                try
                {
                    ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
                    foreach (var srcFile in Directory.GetFiles(stageDir, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(stageDir, srcFile);
                        var dstFile = Path.Combine(targetDir, rel);
                        var dstParent = Path.GetDirectoryName(dstFile);
                        if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
                        File.Copy(srcFile, dstFile, overwrite: true);
                    }
                }
                finally
                {
                    try { Directory.Delete(stageDir, recursive: true); } catch { }
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                }

                if (vpnWasRunning)
                {
                    ServiceControlHelper.StartService(Vpn.RyanVpnController.VpnServiceName, 10000);
                }

                var launchExe = Path.Combine(targetDir, "RyanPrivacy.exe");
                if (File.Exists(launchExe))
                {
                    var psi = new ProcessStartInfo { FileName = launchExe, WorkingDirectory = targetDir, UseShellExecute = true };
                    psi.ArgumentList.Add("--updated");
                    psi.ArgumentList.Add(newVersion);
                    Process.Start(psi);
                }
                return 0;
            }
            catch (Exception ex)
            {
                LogService.Error($"[NativePortableUpdate] Failed: {ex.Message}");
                return 1;
            }
        }
    }
}
