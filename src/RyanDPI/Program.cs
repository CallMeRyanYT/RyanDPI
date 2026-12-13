using System;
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
    }
}
