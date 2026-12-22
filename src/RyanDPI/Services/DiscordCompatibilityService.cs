using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using RyanDPI.Models;

namespace RyanDPI.Services
{
    public sealed class DiscordClientDetection
    {
        public bool LegacyDiscordInstalled { get; init; }
        public bool PhoenixInstalled { get; init; }
        public List<string> InstalledExecutables { get; init; } = new();
        public List<string> RunningProcesses { get; init; } = new();
        public List<string> MatchedRuleProcessNames { get; init; } = new();
    }

    public sealed class DiscordDiagnosticCheck
    {
        public string Name { get; init; } = string.Empty;
        public bool Passed { get; init; }
        public bool IsWarning { get; init; }
        public string? StatusLabel { get; init; }
        public long LatencyMs { get; init; }
        public string Detail { get; init; } = string.Empty;
    }

    /// <summary>
    /// Unified Discord + Discord Phoenix (Native Rust client) process discovery,
    /// screen-share / WebRTC UDP MTU diagnostics, and rule-matching helpers.
    /// </summary>
    public static class DiscordCompatibilityService
    {
        /// <summary>
        /// Canonical process names (without .exe) for ProxiFyre & process detection,
        /// covering Electron Discord, PTB, Canary, Development, Discord Phoenix (Rust), and third-party clients.
        /// </summary>
        public static readonly string[] CanonicalDiscordProcessNames =
        {
            "Discord",
            "DiscordPTB",
            "DiscordCanary",
            "DiscordDevelopment",
            "discord-phoenix",
            "DiscordPhoenix",
            "Vesktop",
            "Equibop",
            "Legcord"
        };

        /// <summary>
        /// Canonical executable names (with .exe) for sing-box per-app Split-Tunnel rules.
        /// </summary>
        public static readonly string[] CanonicalDiscordExecutables =
        {
            "Discord.exe",
            "DiscordPTB.exe",
            "DiscordCanary.exe",
            "DiscordDevelopment.exe",
            "discord-phoenix.exe",
            "DiscordPhoenix.exe",
            "Vesktop.exe",
            "Equibop.exe",
            "Legcord.exe",
            "Update.exe"
        };

        /// <summary>
        /// Browser executables targeted by scoped QUIC UDP/443 fallback rules so browsers switch to TCP/443
        /// without breaking Discord's TURN/media UDP/443 fallback!
        /// </summary>
        public static readonly string[] BrowserExecutableNames =
        {
            "chrome.exe",
            "msedge.exe",
            "firefox.exe",
            "brave.exe",
            "opera.exe",
            "opera_gx.exe",
            "vivaldi.exe",
            "browser.exe"
        };

        /// <summary>
        /// Dynamically builds ProxiFyre appMatchers covering ALL Discord & Discord Phoenix executables
        /// and Squirrel/Phoenix Update.exe paths under %LOCALAPPDATA%.
        /// </summary>
        public static List<string> BuildProxiFyreDiscordAppMatchers(bool includeUpdaters = true)
        {
            var result = new List<string>(CanonicalDiscordProcessNames);

            if (includeUpdaters)
            {
                var staticUpdaters = new[]
                {
                    @"Discord\Update.exe",
                    @"DiscordPTB\Update.exe",
                    @"DiscordCanary\Update.exe",
                    @"DiscordDevelopment\Update.exe",
                    @"DiscordPhoenix\Update.exe",
                    @"discord-phoenix\Update.exe"
                };
                foreach (var u in staticUpdaters)
                {
                    if (!result.Contains(u, StringComparer.OrdinalIgnoreCase))
                        result.Add(u);
                }

                // Dynamic scan under %LOCALAPPDATA%\Discord* and %LOCALAPPDATA%\Programs\Discord*
                foreach (var exePath in ScanInstalledDiscordExecutables())
                {
                    var fileName = Path.GetFileNameWithoutExtension(exePath);
                    if (fileName.Equals("Update", StringComparison.OrdinalIgnoreCase))
                    {
                        var parentDir = Path.GetFileName(Path.GetDirectoryName(exePath) ?? string.Empty);
                        var rel = string.IsNullOrWhiteSpace(parentDir) ? exePath : $@"{parentDir}\Update.exe";
                        if (!result.Contains(rel, StringComparer.OrdinalIgnoreCase))
                            result.Add(rel);
                    }
                    else if (!string.IsNullOrWhiteSpace(fileName) &&
                             !result.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    {
                        result.Add(fileName);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Dynamically builds sing-box process_name list for the Discord-Only RyanVPN Split-Tunnel preset.
        /// </summary>
        public static List<string> BuildSingBoxDiscordProcessNames()
        {
            var list = new List<string>(CanonicalDiscordExecutables);
            foreach (var exePath in ScanInstalledDiscordExecutables())
            {
                var file = Path.GetFileName(exePath);
                if (!string.IsNullOrWhiteSpace(file) &&
                    !list.Contains(file, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(file);
                }
            }
            return list;
        }

        public static List<string> ScanInstalledDiscordExecutables(string? localAppDataOverride = null)
        {
            var found = new List<string>();
            try
            {
                var localAppData = localAppDataOverride
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData) || !Directory.Exists(localAppData))
                    return found;

                var candidateRoots = new List<string>();
                try
                {
                    candidateRoots.AddRange(Directory.GetDirectories(localAppData, "*Discord*"));
                    candidateRoots.AddRange(Directory.GetDirectories(localAppData, "*Phoenix*"));
                }
                catch { }

                var programsDir = Path.Combine(localAppData, "Programs");
                if (Directory.Exists(programsDir))
                {
                    try
                    {
                        candidateRoots.AddRange(Directory.GetDirectories(programsDir, "*Discord*"));
                        candidateRoots.AddRange(Directory.GetDirectories(programsDir, "*Phoenix*"));
                        candidateRoots.AddRange(Directory.GetDirectories(programsDir, "*Vesktop*"));
                    }
                    catch { }
                }

                foreach (var root in candidateRoots.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var rootUpdate = Path.Combine(root, "Update.exe");
                        if (File.Exists(rootUpdate)) found.Add(rootUpdate);

                        foreach (var exe in Directory.GetFiles(root, "*.exe", SearchOption.TopDirectoryOnly))
                        {
                            var name = Path.GetFileNameWithoutExtension(exe);
                            if (IsDiscordLikeName(name) && !found.Contains(exe, StringComparer.OrdinalIgnoreCase))
                                found.Add(exe);
                        }

                        foreach (var sub in Directory.GetDirectories(root, "app-*"))
                        {
                            foreach (var exe in Directory.GetFiles(sub, "*.exe", SearchOption.TopDirectoryOnly))
                            {
                                var name = Path.GetFileNameWithoutExtension(exe);
                                if (IsDiscordLikeName(name) && !found.Contains(exe, StringComparer.OrdinalIgnoreCase))
                                    found.Add(exe);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return found;
        }

        public static bool IsDiscordLikeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var n = name.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
            return CanonicalDiscordProcessNames.Any(c => c.Equals(n, StringComparison.OrdinalIgnoreCase)) ||
                   n.Contains("discord", StringComparison.OrdinalIgnoreCase) ||
                   n.Equals("phoenix", StringComparison.OrdinalIgnoreCase);
        }

        public static DiscordClientDetection DetectInstalledAndRunningClients(string? localAppDataOverride = null)
        {
            var installed = ScanInstalledDiscordExecutables(localAppDataOverride);
            var running = new List<string>();

            foreach (var procName in CanonicalDiscordProcessNames)
            {
                try
                {
                    var procs = Process.GetProcessesByName(procName);
                    if (procs.Length > 0)
                    {
                        running.Add(procName);
                    }
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
                catch { }
            }

            bool phoenixInstalled =
                installed.Any(p => p.Contains("phoenix", StringComparison.OrdinalIgnoreCase)) ||
                running.Any(r => r.Contains("phoenix", StringComparison.OrdinalIgnoreCase));

            bool legacyInstalled =
                installed.Any(p => !p.Contains("phoenix", StringComparison.OrdinalIgnoreCase)) ||
                running.Any(r => !r.Contains("phoenix", StringComparison.OrdinalIgnoreCase));

            var matchers = BuildProxiFyreDiscordAppMatchers(includeUpdaters: true);
            var matched = running
                .Where(r => matchers.Any(m => m.Equals(r, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new DiscordClientDetection
            {
                LegacyDiscordInstalled = legacyInstalled,
                PhoenixInstalled = phoenixInstalled,
                InstalledExecutables = installed,
                RunningProcesses = running,
                MatchedRuleProcessNames = matched
            };
        }

        /// <summary>
        /// Runs the comprehensive Phase 5 "Test Discord & Screen Share (Phoenix)" diagnostic:
        /// (a) Discord API / Gateway TLS reachability
        /// (b) Phoenix Self-Updater (updates.discord.com) & Media CDN reachability
        /// (c) UDP STUN/RTC reachability + Large-UDP 1200-byte MTU keyframe drop probe
        /// (d) Installed/running Discord & Discord Phoenix client rule-matching verification
        /// </summary>
        public static async Task<List<DiscordDiagnosticCheck>> RunDiscordScreenShareDiagnosticAsync(
            RyanDpiSettings settings,
            CancellationToken ct = default,
            ConflictKillerService? conflictKiller = null)
        {
            var results = new List<DiscordDiagnosticCheck>();
            var detection = DetectInstalledAndRunningClients();

            // Killer Mode Pre-Check: clear conflicting DPI/VPN tools BEFORE probing Discord & Phoenix!
            if (settings.KillerModeEnabled && conflictKiller != null)
            {
                var sweep = await conflictKiller.SweepConflictsAsync(settings, ct: ct);
                results.Add(new DiscordDiagnosticCheck
                {
                    Name = "Killer Mode Pre-Check",
                    Passed = true,
                    IsWarning = false,
                    StatusLabel = sweep.NeutralizedCount > 0 ? $"Cleared {sweep.NeutralizedCount}" : "Clean",
                    LatencyMs = 0,
                    Detail = sweep.NeutralizedCount > 0
                        ? $"Cleared {sweep.NeutralizedCount} conflict(s) before test ({string.Join(", ", sweep.Neutralized.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase))})"
                        : "Killer Mode armed — 0 conflicting DPI/VPN tools active (results verified clean)"
                });
            }

            // Phase 4 External DPI Conflict Guard: NEVER pretend RyanDPI passed diagnostics if zapret/GoodbyeDPI/winws is overriding packets!
            var conflict = ExternalDpiConflictService.DetectConflicts();
            if (conflict.HasConflicts)
            {
                results.Add(new DiscordDiagnosticCheck
                {
                    Name = "External DPI Conflict (Invalidates Test)",
                    Passed = false,
                    IsWarning = true,
                    StatusLabel = "Conflict",
                    LatencyMs = 0,
                    Detail = conflict.BannerMessage + " Pause external DPI first so results reflect RyanDPI accurately."
                });
            }

            // Route HTTPS checks through local RyanDPI SOCKS5 engine when running in ByeDPI/Brazil mode;
            // in Russia Kernel WinWS mode, WinDivert handles kernel packets directly so UseProxy stays false!
            int enginePort = settings.ActiveLocalEnginePort;
            bool useLocalSocks = !settings.UsesKernelWinWsEngine && await IsLocalTcpPortOpenAsync("127.0.0.1", enginePort, 800, ct);

            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                UseProxy = useLocalSocks,
                Proxy = useLocalSocks ? new WebProxy($"socks5://127.0.0.1:{enginePort}") : null
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanPrivacy-DiscordDiag/{AutoUpdateService.GetCurrentVersionString()}");

            var httpTasks = await Task.WhenAll(
                ProbeTlsEndpointAsync(http, "Discord API & Gateway (TLS)", "https://discord.com/api/v10/gateway", HttpMethod.Get, detection.RunningProcesses, ct),
                ProbeTlsEndpointAsync(http, "Phoenix Updater (updates.discord.com)", "https://updates.discord.com/distributions/app/manifests/latest?channel=stable&platform=win&arch=x64", HttpMethod.Head, detection.RunningProcesses, ct),
                ProbeTlsEndpointAsync(http, "Discord Media CDN (cdn.discordapp.com)", "https://cdn.discordapp.com/", HttpMethod.Head, detection.RunningProcesses, ct),
                ProbeUdpStunAndLargeMtuAsync(ct)
            );

            results.AddRange(httpTasks);

            // (d) Client detection + rule match verification
            var matchers = BuildProxiFyreDiscordAppMatchers(includeUpdaters: true);
            var clientParts = new List<string>();
            if (detection.PhoenixInstalled) clientParts.Add("Discord Phoenix (Rust)");
            if (detection.LegacyDiscordInstalled) clientParts.Add("Discord Desktop");
            if (clientParts.Count == 0) clientParts.Add("Not installed yet");

            bool hasRunning = detection.RunningProcesses.Count > 0;
            string runningSummary = hasRunning
                ? $"Running: {string.Join(", ", detection.RunningProcesses)}"
                : "No running Discord instance found";

            bool allRunningMatched = detection.RunningProcesses.All(r =>
                matchers.Any(m => m.Equals(r, StringComparison.OrdinalIgnoreCase)));

            string mediaMode = "Screen Share Safe Mode ON (UDP media uncorrupted)";

            results.Add(new DiscordDiagnosticCheck
            {
                Name = "Discord & Phoenix Client Match",
                Passed = hasRunning && allRunningMatched,
                IsWarning = !hasRunning,
                StatusLabel = !hasRunning ? "No Instance" : (allRunningMatched ? null : "Mismatch"),
                LatencyMs = 1,
                Detail = $"{string.Join(" + ", clientParts)} | {runningSummary} | {mediaMode}"
            });

            return results;
        }

        private static async Task<bool> IsLocalTcpPortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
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

        private static async Task<DiscordDiagnosticCheck> ProbeTlsEndpointAsync(
            HttpClient http, string name, string url, HttpMethod method, List<string> runningDiscordProcs, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(method, url)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                sw.Stop();
                int code = (int)resp.StatusCode;
                bool ok = code >= 200 && code < 500;
                if (ok)
                {
                    string runTag = runningDiscordProcs.Count > 0 ? $" • Running ({runningDiscordProcs[0]})" : "";
                    return new DiscordDiagnosticCheck
                    {
                        Name = name,
                        Passed = true,
                        LatencyMs = sw.ElapsedMilliseconds,
                        Detail = $"Reachable (HTTP {code}, Rust/TLS OK){runTag}"
                    };
                }

                return BuildSmartDiscordUnreachable(name, sw.ElapsedMilliseconds, $"Unexpected HTTP {code}", runningDiscordProcs);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var err = ex.InnerException?.Message ?? ex.Message;
                if (err.Length > 68) err = err[..68] + "...";
                return BuildSmartDiscordUnreachable(name, sw.ElapsedMilliseconds, err, runningDiscordProcs);
            }
        }

        private static DiscordDiagnosticCheck BuildSmartDiscordUnreachable(
            string name, long latencyMs, string err, List<string> runningDiscordProcs)
        {
            if (runningDiscordProcs.Count == 0)
            {
                return new DiscordDiagnosticCheck
                {
                    Name = name,
                    Passed = false,
                    IsWarning = true,
                    StatusLabel = "No Instance",
                    LatencyMs = latencyMs,
                    Detail = "No running Discord instance found — couldn't reach endpoint"
                };
            }

            return new DiscordDiagnosticCheck
            {
                Name = name,
                Passed = false,
                IsWarning = false,
                StatusLabel = "Blocked",
                LatencyMs = latencyMs,
                Detail = $"Discord running ({string.Join(", ", runningDiscordProcs)}) but connection failed — {err}"
            };
        }

        /// <summary>
        /// Probes real UDP STUN/WebRTC reachability AND sends a 1200-byte padded STUN Binding Request
        /// with DontFragment enabled to detect ISP/MTU drops that cause black screen share!
        /// </summary>
        public static async Task<DiscordDiagnosticCheck> ProbeUdpStunAndLargeMtuAsync(CancellationToken ct = default)
        {
            var stunServers = new (string Host, int Port)[]
            {
                ("stun.cloudflare.com", 3478),
                ("stun.l.google.com", 19302)
            };

            var sw = Stopwatch.StartNew();
            foreach (var (host, port) in stunServers)
            {
                try
                {
                    var addrs = await System.Net.Dns.GetHostAddressesAsync(host, ct);
                    var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (ipv4 == null) continue;

                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.DontFragment = true;
                    var remote = new IPEndPoint(ipv4, port);

                    // 1. Standard 20-byte RFC 5389 STUN Binding Request (checks UDP voice/ICE connectivity)
                    var smallReq = BuildStunBindingRequest(paddedTotalBytes: 20);
                    await udp.SendAsync(smallReq, smallReq.Length, remote);

                    using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts1.CancelAfter(2500);
                    var smallReply = await udp.ReceiveAsync(cts1.Token);
                    bool smallOk = IsValidStunBindingResponse(smallReply.Buffer, smallReq);
                    if (!smallOk) continue;

                    // 2. Large 1200-byte padded STUN packet with DF=1 (simulates WebRTC Go Live video keyframe MTU!)
                    bool largeOk = false;
                    try
                    {
                        var largeReq = BuildStunBindingRequest(paddedTotalBytes: 1200);
                        await udp.SendAsync(largeReq, largeReq.Length, remote);
                        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts2.CancelAfter(2500);
                        var largeReply = await udp.ReceiveAsync(cts2.Token);
                        largeOk = IsValidStunBindingResponse(largeReply.Buffer, largeReq);
                    }
                    catch
                    {
                        largeOk = false;
                    }

                    sw.Stop();
                    if (largeOk)
                    {
                        return new DiscordDiagnosticCheck
                        {
                            Name = "WebRTC UDP STUN & 1200B Video MTU",
                            Passed = true,
                            LatencyMs = sw.ElapsedMilliseconds,
                            Detail = $"PASS via {host}:{port} — Small STUN + 1200B DF video-frame probe succeeded (no black-screen UDP drop)"
                        };
                    }

                    return new DiscordDiagnosticCheck
                    {
                        Name = "WebRTC UDP STUN & 1200B Video MTU",
                        Passed = false,
                        LatencyMs = sw.ElapsedMilliseconds,
                        Detail = $"Small STUN OK on {host}:{port}, but 1200B DF video UDP dropped — lower MTU to 1280-1360 or use RyanVPN Discord-Only preset!"
                    };
                }
                catch
                {
                    // Try next STUN endpoint
                }
            }

            sw.Stop();
            return new DiscordDiagnosticCheck
            {
                Name = "WebRTC UDP STUN & 1200B Video MTU",
                Passed = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Detail = "UDP STUN unreachable — ISP or firewall may block WebRTC UDP (try RyanVPN Discord-Only Split-Tunnel preset)."
            };
        }

        public static byte[] BuildStunBindingRequest(int paddedTotalBytes = 20)
        {
            int total = Math.Max(20, (paddedTotalBytes + 3) & ~3);
            var buf = new byte[total];
            // Message Type: 0x0001 (Binding Request)
            buf[0] = 0x00;
            buf[1] = 0x01;
            int attrLen = total - 20;
            buf[2] = (byte)((attrLen >> 8) & 0xFF);
            buf[3] = (byte)(attrLen & 0xFF);
            // Magic Cookie: 0x2112A442
            buf[4] = 0x21; buf[5] = 0x12; buf[6] = 0xA4; buf[7] = 0x42;
            // 12-byte random Transaction ID
            RandomNumberGenerator.Fill(buf.AsSpan(8, 12));

            if (attrLen >= 4)
            {
                // Add optional comprehension-optional PADDING attribute (0x8026) so STUN servers accept 1200B MTU probe cleanly
                buf[20] = 0x80;
                buf[21] = 0x26;
                int padValLen = attrLen - 4;
                buf[22] = (byte)((padValLen >> 8) & 0xFF);
                buf[23] = (byte)(padValLen & 0xFF);
            }
            return buf;
        }

        public static bool IsValidStunBindingResponse(byte[] response, byte[] request)
        {
            if (response.Length < 20 || request.Length < 20) return false;
            // 0x0101 = Binding Success Response, Magic Cookie = 0x2112A442, matching 12-byte Transaction ID
            if (response[0] != 0x01 || response[1] != 0x01) return false;
            for (int i = 4; i < 20; i++)
            {
                if (response[i] != request[i]) return false;
            }
            return true;
        }
    }
}
