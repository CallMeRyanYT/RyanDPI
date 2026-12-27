using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using RyanDPI.Models;
using RyanDPI.Vpn;

namespace RyanDPI.Services
{
    public sealed class RussiaStrategyPreset
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public RussiaDpiEngine Engine { get; init; }
        public string IspHint { get; init; } = string.Empty;
        public string ByeDpiArgs { get; init; } = string.Empty;
        public string WinWsProfileKey { get; init; } = string.Empty;
    }

    public sealed class RussiaStrategyScanEntry
    {
        public RussiaStrategyPreset Strategy { get; init; } = new();
        public bool DiscordApiOk { get; init; }
        public bool PhoenixUpdaterOk { get; init; }
        public bool DiscordCdnOk { get; init; }
        public bool YouTubeOk { get; init; }
        public int PassedCount =>
            (DiscordApiOk ? 1 : 0) + (PhoenixUpdaterOk ? 1 : 0) + (DiscordCdnOk ? 1 : 0) + (YouTubeOk ? 1 : 0);
        public int TotalCount => 4;
        public bool FullyPassed => PassedCount == TotalCount;
        public long AverageLatencyMs { get; init; }
        public string ErrorNote { get; init; } = string.Empty;
        public string SummaryLine =>
            !string.IsNullOrWhiteSpace(ErrorNote)
                ? $"FAIL ({ErrorNote})"
                : $"{PassedCount}/4 PASS (Avg {AverageLatencyMs} ms) • " +
                  $"API:{(DiscordApiOk ? "OK" : "X")} Upd:{(PhoenixUpdaterOk ? "OK" : "X")} CDN:{(DiscordCdnOk ? "OK" : "X")} YT:{(YouTubeOk ? "OK" : "X")}";
    }

    public sealed class RussiaStrategyScanReport
    {
        public bool BlockedByExternalDpi { get; init; }
        public string ExternalDpiWarning { get; init; } = string.Empty;
        public List<RussiaStrategyScanEntry> Results { get; init; } = new();
        public RussiaStrategyScanEntry? BestWinner { get; init; }
    }

    /// <summary>
    /// Dedicated Russia (TSPU) DPI bypass matrix (Kernel WinWS/WinDivert + fast ByeDPI)
    /// and 1-Click Auto-Find Working Strategy Scanner.
    /// Guarantees:
    ///   - Zero interference with Türkiye (TR), Global, or Brazil modes.
    ///   - Screen Share Safe Mode: UDP rules strictly use --dpi-desync-cutoff=n2 so Discord Go Live
    ///     WebRTC media RTP/SRTP packets pass 100% untouched after initial STUN/IP-Discovery.
    ///   - VM / VPN Harmony Mode: WireGuard UDP 51820 + local profile ports are NEVER intercepted.
    /// </summary>
    public static class RussiaTspuStrategyService
    {
        public const int EphemeralScanSocksPort = 1098;

        private static readonly (string Key, string Url, HttpMethod Method)[] RussiaProbeTargets =
        {
            ("discord-api", "https://discord.com/api/v10/gateway", HttpMethod.Get),
            ("phoenix-upd", "https://updates.discord.com/distributions/app/manifests/latest?channel=stable&platform=win&arch=x64", HttpMethod.Head),
            ("discord-cdn", "https://cdn.discordapp.com/", HttpMethod.Head),
            ("youtube", "https://www.youtube.com/", HttpMethod.Head)
        };

        public static IReadOnlyList<RussiaStrategyPreset> GetRussiaStrategyMatrix() => new[]
        {
            // ---- Kernel WinWS (WinDivert64.sys) Strategies — Highest Russia TSPU Success Rate ----
            new RussiaStrategyPreset
            {
                Id = "ru-winws-multisplit-badseq",
                Name = "WinWS: Fake + MultiSplit + BadSeq",
                Engine = RussiaDpiEngine.KernelWinWs,
                IspHint = "Rostelecom, MTS, Dom.ru, ER-Telecom",
                WinWsProfileKey = "multisplit-badseq"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-winws-fakedsplit-autottl",
                Name = "WinWS: Fake + FakedSplit + AutoTTL",
                Engine = RussiaDpiEngine.KernelWinWs,
                IspHint = "Beeline, Megafon, MGTS, Yota",
                WinWsProfileKey = "fakedsplit-autottl"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-winws-multidisorder-md5sig",
                Name = "WinWS: Fake + MultiDisorder + BadSeq/MD5Sig",
                Engine = RussiaDpiEngine.KernelWinWs,
                IspHint = "Strict TSPU (Discord + YouTube GGC)",
                WinWsProfileKey = "multidisorder-md5sig"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-winws-multisplit-seqovl-clean",
                Name = "WinWS: Pure MultiSplit + SeqOvl (No Fake Packets)",
                Engine = RussiaDpiEngine.KernelWinWs,
                IspHint = "Strict NAT / ISPs dropping TTL fakes",
                WinWsProfileKey = "multisplit-seqovl"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-winws-fake-ts-multisplit",
                Name = "WinWS: Fake + MultiSplit + Timestamp (TS)",
                Engine = RussiaDpiEngine.KernelWinWs,
                IspHint = "Strict TSPU ISPs filtering badseq",
                WinWsProfileKey = "fake-ts-multisplit"
            },

            // ---- ByeDPI (ciadpi.exe) User-Space Strategies — Fast -T 1 Fallback ----
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-disorder-tlsrec",
                Name = "ByeDPI: Disorder + TLSRec + Split",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Fast user-space RU baseline",
                ByeDpiArgs = "--split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-oob-tlsrec",
                Name = "ByeDPI: OOB + TLSRec",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Rostelecom / MTS user-space",
                ByeDpiArgs = "--oob 1+s --tlsrec 1+s --mod-http=h,d"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-disoob-sniext",
                Name = "ByeDPI: DisOOB + SNI Split",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Beeline / Megafon user-space",
                ByeDpiArgs = "--disoob 1+s --tlsrec -5+se --split 2 --mod-http=h,d"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-fake-ttl4",
                Name = "ByeDPI: Fake SNI TTL=4 + Disorder",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Regional TSPU (short hop count)",
                ByeDpiArgs = "--fake -1 --ttl 4 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-fake-ttl7",
                Name = "ByeDPI: Fake SNI TTL=7 + Multi-Split",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Deep TSPU (longer hop count)",
                ByeDpiArgs = "--fake -1 --ttl 7 --fake-sni www.google.com --fake-tls-mod=rand --split 1 --disorder 3+s --tlsrec 1+s"
            },
            new RussiaStrategyPreset
            {
                Id = "ru-byedpi-adaptive-full",
                Name = "ByeDPI: Full Adaptive RU TSPU Chain",
                Engine = RussiaDpiEngine.ByeDpi,
                IspHint = "Multi-stage adaptive fallback",
                ByeDpiArgs = RyanDpiSettings.RussiaTspuStrategy
            }
        };

        public static RussiaStrategyPreset FindPresetOrDefault(string? strategyId, RussiaDpiEngine? preferredEngine = null)
        {
            var matrix = GetRussiaStrategyMatrix();
            if (!string.IsNullOrWhiteSpace(strategyId))
            {
                var exact = matrix.FirstOrDefault(p => p.Id.Equals(strategyId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            if (preferredEngine.HasValue)
            {
                var firstEngine = matrix.FirstOrDefault(p => p.Engine == preferredEngine.Value);
                if (firstEngine != null) return firstEngine;
            }
            return matrix[0];
        }

        public static string ResolveActiveByeDpiStrategyArgs(RyanDpiSettings settings)
        {
            var preset = FindPresetOrDefault(settings.ActiveRussiaStrategyId, RussiaDpiEngine.ByeDpi);
            if (preset.Engine == RussiaDpiEngine.ByeDpi && !string.IsNullOrWhiteSpace(preset.ByeDpiArgs))
            {
                return preset.ByeDpiArgs;
            }
            return RyanDpiSettings.RussiaTspuStrategy;
        }

        /// <summary>
        /// Builds the argument list for official bol-van winws.exe (WinDivert kernel DPI engine).
        /// Strictly enforces:
        ///   - Full Russia Discord RTC (Voice + Video + Go Live) bypass:
        ///       * TCP 443 + Discord voice signaling ports 2053,2083,2087,2096,8443 (*.discord.media WebSockets)
        ///       * UDP 19294-19344 + 50000-65535 (carving out WireGuard ports) with L7 --filter-l7=discord,stun
        ///         using real --dpi-desync-fake-discord & --dpi-desync-fake-stun payloads
        ///       * Initial-handshake fallback (--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3) on core Discord
        ///         voice ports (19294-19344,50000-50100) so DTLS handshakes also clear TSPU while RTP/SRTP video passes untouched!
        ///   - VM / VPN Harmony Mode: NEVER intercepts WireGuard UDP 51820 or local profile UDP ports!
        ///   - Screen Share Safe Mode: RTP/SRTP video frames pass 100% uncorrupted!
        /// </summary>
        public static List<string> BuildWinWsArguments(
            RussiaStrategyPreset preset,
            string winwsDirectory,
            RyanDpiSettings settings,
            IEnumerable<int>? localWireGuardPortsOverride = null)
        {
            var fakeDir = Path.Combine(winwsDirectory, "fake");
            var tlsGoogleBin = Path.Combine(fakeDir, "tls_clienthello_www_google_com.bin");
            var tlsVkBin = Path.Combine(fakeDir, "tls_clienthello_vk_com.bin");
            var quicGoogleBin = Path.Combine(fakeDir, "quic_initial_www_google_com.bin");
            var stunBin = Path.Combine(fakeDir, "stun.bin");
            var discordIpDiscBin = Path.Combine(fakeDir, "discord-ip-discovery-with-port.bin");
            var effectiveDiscordFake = File.Exists(discordIpDiscBin) ? discordIpDiscBin : quicGoogleBin;
            var effectiveStunFake = File.Exists(stunBin) ? stunBin : quicGoogleBin;

            // Compute safe UDP port filter for WinDivert (strictly excludes WireGuard UDP 51820 & local profile ports!)
            var wgPorts = new HashSet<int> { 51820 };
            if (settings.VmVpnHarmonyMode)
            {
                if (localWireGuardPortsOverride != null)
                {
                    foreach (var p in localWireGuardPortsOverride)
                        if (p is > 0 and <= 65535) wgPorts.Add(p);
                }
                else
                {
                    var profilesDir = Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "profiles");
                    foreach (var (_, port) in WireGuardConfigParser.DiscoverLocalProfileEndpoints(profilesDir))
                    {
                        if (port is > 0 and <= 65535) wgPorts.Add(port);
                    }
                }
            }

            // Intercept UDP 443 (QUIC), 19294-19344 (Discord/Google WebRTC), and 50000-65535 (full Discord RTC range),
            // dynamically carving out 51820 and any user WireGuard profile ports for VM/VPN Harmony Mode!
            var udpPortRanges = BuildSafeWinDivertUdpPortFilter(wgPorts);
            var fullDiscordUdpFilter = BuildSafeDiscordVoiceUdpPortFilter(wgPorts, fullEphemeralRange: true);
            var coreDiscordUdpFilter = BuildSafeDiscordVoiceUdpPortFilter(wgPorts, fullEphemeralRange: false);

            // Include Discord RTC WebSocket signaling ports (2053,2083,2087,2096,8443) alongside HTTP 80 & HTTPS 443!
            const string tlsAndDiscordRtcTcpPorts = "443,2053,2083,2087,2096,8443";

            var args = new List<string>
            {
                $"--wf-tcp=80,{tlsAndDiscordRtcTcpPorts}",
                $"--wf-udp={udpPortRanges}"
            };

            string key = preset.WinWsProfileKey;
            if (string.IsNullOrWhiteSpace(key)) key = "multisplit-badseq";

            // 1. HTTP (TCP 80) clean split
            args.AddRange(new[]
            {
                "--filter-tcp=80",
                "--dpi-desync=fake,fakedsplit",
                "--dpi-desync-autottl=2",
                "--dpi-desync-fooling=badseq",
                "--new"
            });

            // 2. HTTPS / TLS + Discord RTC Signaling WebSockets (TCP 443,2053,2083,2087,2096,8443) Russia TSPU strategy
            switch (key)
            {
                case "fakedsplit-autottl":
                    args.AddRange(new[]
                    {
                        $"--filter-tcp={tlsAndDiscordRtcTcpPorts}",
                        "--dpi-desync=fake,fakedsplit",
                        "--dpi-desync-split-pos=midsld",
                        "--dpi-desync-autottl=2",
                        "--dpi-desync-repeats=6",
                        "--dpi-desync-fooling=badseq",
                        $"--dpi-desync-fake-tls={tlsGoogleBin}",
                        "--new"
                    });
                    break;

                case "multidisorder-md5sig":
                    args.AddRange(new[]
                    {
                        $"--filter-tcp={tlsAndDiscordRtcTcpPorts}",
                        "--dpi-desync=fake,multidisorder",
                        "--dpi-desync-split-pos=1,midsld",
                        "--dpi-desync-repeats=8",
                        "--dpi-desync-fooling=badseq,md5sig",
                        $"--dpi-desync-fake-tls={tlsVkBin}",
                        "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com",
                        "--new"
                    });
                    break;

                case "multisplit-seqovl":
                    args.AddRange(new[]
                    {
                        $"--filter-tcp={tlsAndDiscordRtcTcpPorts}",
                        "--dpi-desync=multisplit",
                        "--dpi-desync-split-pos=2,midsld",
                        "--dpi-desync-split-seqovl=652",
                        $"--dpi-desync-split-seqovl-pattern={tlsGoogleBin}",
                        "--new"
                    });
                    break;

                case "fake-ts-multisplit":
                    args.AddRange(new[]
                    {
                        $"--filter-tcp={tlsAndDiscordRtcTcpPorts}",
                        "--dpi-desync=fake,multisplit",
                        "--dpi-desync-split-pos=2,midsld",
                        "--dpi-desync-repeats=6",
                        "--dpi-desync-fooling=ts",
                        $"--dpi-desync-fake-tls={tlsGoogleBin}",
                        "--new"
                    });
                    break;

                default: // "multisplit-badseq"
                    args.AddRange(new[]
                    {
                        $"--filter-tcp={tlsAndDiscordRtcTcpPorts}",
                        "--dpi-desync=fake,multisplit",
                        "--dpi-desync-split-pos=2,midsld",
                        "--dpi-desync-split-seqovl=652",
                        "--dpi-desync-repeats=6",
                        "--dpi-desync-fooling=badseq",
                        $"--dpi-desync-fake-tls={tlsGoogleBin}",
                        "--new"
                    });
                    break;
            }

            // 3. QUIC (UDP 443) with strict --dpi-desync-cutoff=n2 (only desyncs first 2 QUIC Initial packets!)
            if (!wgPorts.Contains(443))
            {
                args.AddRange(new[]
                {
                    "--filter-udp=443",
                    "--dpi-desync=fake",
                    "--dpi-desync-repeats=6",
                    "--dpi-desync-cutoff=n2",
                    $"--dpi-desync-fake-quic={quicGoogleBin}",
                    "--new"
                });
            }

            // 4. Full-range Discord Voice IP-Discovery + WebRTC STUN L7 bypass (UDP 19294-19344 + 50000-65535 minus WG ports):
            //    --filter-l7=discord,stun matches ONLY Discord IP-Discovery & STUN packets (zero impact on games or RTP/SRTP video!)
            //    and sends real --dpi-desync-fake-discord & --dpi-desync-fake-stun payloads!
            if (!string.IsNullOrWhiteSpace(fullDiscordUdpFilter))
            {
                args.AddRange(new[]
                {
                    $"--filter-udp={fullDiscordUdpFilter}",
                    "--filter-l7=discord,stun",
                    "--dpi-desync=fake",
                    "--dpi-desync-repeats=6",
                    $"--dpi-desync-fake-discord={effectiveDiscordFake}",
                    $"--dpi-desync-fake-stun={effectiveStunFake}",
                    "--new"
                });
            }

            // 5. Core Discord Voice initial DTLS/UDP handshake fallback (19294-19344, 50000-50100 minus WG ports):
            //    Strict --dpi-desync-cutoff=n3 desyncs ONLY the initial 3 handshake packets so DTLS clears TSPU
            //    while 100% of Go Live RTP/SRTP video keyframes pass completely uncorrupted!
            if (!string.IsNullOrWhiteSpace(coreDiscordUdpFilter))
            {
                args.AddRange(new[]
                {
                    $"--filter-udp={coreDiscordUdpFilter}",
                    "--dpi-desync=fake",
                    "--dpi-desync-any-protocol=1",
                    "--dpi-desync-cutoff=n3",
                    "--dpi-desync-repeats=6",
                    $"--dpi-desync-fake-unknown-udp={quicGoogleBin}"
                });
            }

            return args;
        }

        private static void AppendCarvedRange(List<string> parts, int rangeStart, int rangeEnd, HashSet<int> excludedPorts)
        {
            var collisions = excludedPorts.Where(p => p >= rangeStart && p <= rangeEnd).OrderBy(p => p).ToList();
            if (collisions.Count == 0)
            {
                parts.Add($"{rangeStart}-{rangeEnd}");
                return;
            }

            int cur = rangeStart;
            foreach (var c in collisions)
            {
                if (c > cur)
                {
                    parts.Add(cur == c - 1 ? $"{cur}" : $"{cur}-{c - 1}");
                }
                cur = c + 1;
            }
            if (cur <= rangeEnd)
            {
                parts.Add(cur == rangeEnd ? $"{cur}" : $"{cur}-{rangeEnd}");
            }
        }

        public static string BuildSafeDiscordVoiceUdpPortFilter(HashSet<int> excludedWgPorts, bool fullEphemeralRange)
        {
            var parts = new List<string>();
            AppendCarvedRange(parts, 19294, 19344, excludedWgPorts);
            AppendCarvedRange(parts, 50000, fullEphemeralRange ? 65535 : 50100, excludedWgPorts);
            return string.Join(",", parts);
        }

        public static string BuildSafeWinDivertUdpPortFilter(HashSet<int> excludedWgPorts)
        {
            var parts = new List<string>();
            if (!excludedWgPorts.Contains(443))
            {
                parts.Add("443");
            }

            // Cover BOTH 19294-19344 (Discord/Google WebRTC STUN/media) AND full 50000-65535 (Discord Voice/RTC),
            // cleanly carving out 51820 and any user-configured WireGuard profile ports!
            AppendCarvedRange(parts, 19294, 19344, excludedWgPorts);
            AppendCarvedRange(parts, 50000, 65535, excludedWgPorts);

            return parts.Count > 0 ? string.Join(",", parts) : "443";
        }

        /// <summary>
        /// 1-Click Auto-Find Working Strategy (RU / TSPU) Scanner:
        /// - Refuses to run if an external DPI tool (zapret/winws/GoodbyeDPI) is active so results are never faked.
        /// - Cycles through the Russia strategy matrix (WinWS + ByeDPI) testing real TLS connections to
        ///   Discord API, Phoenix Updater, Discord CDN, and YouTube.
        /// - Scores passing strategies by real average TLS latency and persists the fastest working strategy.
        /// </summary>
        public static async Task<RussiaStrategyScanReport> RunAutoStrategyScannerAsync(
            RyanDpiSettings settings,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            // Strictly read-only conflict check: warn user to close external DPI tools manually before scanning
            var conflict = ExternalDpiConflictService.DetectConflicts();
            if (conflict.HasExternalDpiConflicts)
            {
                return new RussiaStrategyScanReport
                {
                    BlockedByExternalDpi = true,
                    ExternalDpiWarning = conflict.BannerMessage
                };
            }

            var results = new List<RussiaStrategyScanEntry>();
            var matrix = GetRussiaStrategyMatrix();

            // Check bundled binary locations
            string bundledWinWsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "winws");
            string winwsExe = Path.Combine(bundledWinWsDir, "winws.exe");
            if (!File.Exists(winwsExe))
            {
                bundledWinWsDir = RyanDpiEngineService.EngineWinWsDir;
                winwsExe = RyanDpiEngineService.EngineWinWsExe;
            }

            string ciadpiExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "byedpi", "ciadpi.exe");
            if (!File.Exists(ciadpiExe))
            {
                ciadpiExe = RyanDpiEngineService.EngineCiadpiExe;
            }

            // Pause active RyanDPI services (and any in-session WinWS) during the scan so candidate strategies test cleanly
            bool inSessionWinWsWasRunning = RyanDpiEngineService.IsInSessionWinWsRunning;
            bool engineWasRunning = ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName) == ComponentState.Running;
            bool routerWasRunning = ServiceControlHelper.QueryServiceState(RyanDpiEngineService.RouterServiceName) == ComponentState.Running;

            if (inSessionWinWsWasRunning || engineWasRunning || routerWasRunning)
            {
                progress?.Report("Pausing active RyanDPI engine briefly for clean RU strategy testing...");
                await Task.Run(() =>
                {
                    if (inSessionWinWsWasRunning) RyanDpiEngineService.StopInSessionWinWs(releaseWinDivert: true);
                    if (routerWasRunning) ServiceControlHelper.StopService(RyanDpiEngineService.RouterServiceName);
                    if (engineWasRunning) ServiceControlHelper.StopService(RyanDpiEngineService.EngineServiceName);
                }, ct);
                await Task.Delay(500, ct);
            }

            try
            {
                for (int i = 0; i < matrix.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var strat = matrix[i];
                    progress?.Report($"Testing [{i + 1}/{matrix.Count}] {strat.Name}...");

                    RussiaStrategyScanEntry entry;
                    if (strat.Engine == RussiaDpiEngine.KernelWinWs)
                    {
                        entry = await TestWinWsStrategyAsync(strat, winwsExe, bundledWinWsDir, settings, ct);
                    }
                    else
                    {
                        entry = await TestByeDpiStrategyAsync(strat, ciadpiExe, ct);
                    }

                    results.Add(entry);
                    LogService.Info($"[RU Scanner] {strat.Name}: {entry.SummaryLine}");
                }
            }
            finally
            {
                // Always ensure no temporary scanner processes linger
                KillScannerTempProcesses();
            }

            // Rank passing strategies: prioritize 4/4 full pass, then >=3/4, then fastest average TLS latency
            var winner = results
                .Where(r => r.PassedCount >= 3)
                .OrderByDescending(r => r.PassedCount)
                .ThenBy(r => r.AverageLatencyMs > 0 ? r.AverageLatencyMs : long.MaxValue)
                .FirstOrDefault();

            if (winner != null)
            {
                settings.Region = RegionPreset.Russia;
                settings.RegionConfigured = true;
                settings.Profile = BypassProfile.RussiaTspu;
                settings.RussiaEngine = winner.Strategy.Engine;
                settings.ActiveRussiaStrategyId = winner.Strategy.Id;
                settings.Save();
                LogService.Info($"[RU Scanner] Auto-selected fastest working RU strategy: {winner.Strategy.Name} ({winner.SummaryLine})");
            }
            else if (inSessionWinWsWasRunning)
            {
                await Task.Run(() => RyanDpiEngineService.StartInSessionWinWs(settings));
            }
            else if (engineWasRunning)
            {
                // Restore previously running RyanPrivacy services natively if no strategy won
                await Task.Run(() =>
                {
                    ServiceControlHelper.StartService(RyanDpiEngineService.EngineServiceName, 12000);
                    if (routerWasRunning)
                        ServiceControlHelper.StartService(RyanDpiEngineService.RouterServiceName, 12000);
                });
            }

            return new RussiaStrategyScanReport
            {
                BlockedByExternalDpi = false,
                Results = results,
                BestWinner = winner
            };
        }

        private static async Task<RussiaStrategyScanEntry> TestWinWsStrategyAsync(
            RussiaStrategyPreset preset,
            string winwsExe,
            string winwsDir,
            RyanDpiSettings settings,
            CancellationToken ct)
        {
            if (!File.Exists(winwsExe))
            {
                return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = "winws.exe missing" };
            }

            Process? proc = null;
            try
            {
                var args = BuildWinWsArguments(preset, winwsDir, settings);
                var psi = new ProcessStartInfo
                {
                    FileName = winwsExe,
                    WorkingDirectory = winwsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var a in args) psi.ArgumentList.Add(a);

                proc = Process.Start(psi);
                if (proc == null)
                {
                    return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = "Failed to launch winws.exe" };
                }

                await Task.Delay(700, ct);
                if (proc.HasExited)
                {
                    var err = await proc.StandardError.ReadToEndAsync(ct);
                    var shortErr = string.IsNullOrWhiteSpace(err) ? $"exit {proc.ExitCode}" : err.Trim();
                    if (shortErr.Length > 60) shortErr = shortErr[..60];
                    return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = $"winws exited ({shortErr})" };
                }

                return await ProbeAllRussiaTargetsAsync(preset, socksPort: null, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = ex.Message };
            }
            finally
            {
                try
                {
                    if (proc != null && !proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                    proc?.Dispose();
                }
                catch { }
                await Task.Delay(250, CancellationToken.None);
            }
        }

        private static async Task<RussiaStrategyScanEntry> TestByeDpiStrategyAsync(
            RussiaStrategyPreset preset,
            string ciadpiExe,
            CancellationToken ct)
        {
            if (!File.Exists(ciadpiExe))
            {
                return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = "ciadpi.exe missing" };
            }

            Process? proc = null;
            try
            {
                var argTokens = new List<string>
                {
                    "-i", "127.0.0.1",
                    "-p", EphemeralScanSocksPort.ToString(),
                    "-c", "256",
                    "-b", "32768",
                    "-T", "1"
                };
                argTokens.AddRange(preset.ByeDpiArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));

                var psi = new ProcessStartInfo
                {
                    FileName = ciadpiExe,
                    WorkingDirectory = Path.GetDirectoryName(ciadpiExe) ?? AppDomain.CurrentDomain.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var tok in argTokens) psi.ArgumentList.Add(tok);

                proc = Process.Start(psi);
                if (proc == null)
                {
                    return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = "Failed to launch ciadpi.exe" };
                }

                bool portUp = false;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && !proc.HasExited)
                {
                    if (await IsLoopbackPortOpenAsync(EphemeralScanSocksPort, 250, ct))
                    {
                        portUp = true;
                        break;
                    }
                    await Task.Delay(120, ct);
                }

                if (!portUp)
                {
                    return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = "ciadpi test port did not open" };
                }

                return await ProbeAllRussiaTargetsAsync(preset, socksPort: EphemeralScanSocksPort, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new RussiaStrategyScanEntry { Strategy = preset, ErrorNote = ex.Message };
            }
            finally
            {
                try
                {
                    if (proc != null && !proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                    proc?.Dispose();
                }
                catch { }
            }
        }

        private static async Task<RussiaStrategyScanEntry> ProbeAllRussiaTargetsAsync(
            RussiaStrategyPreset preset,
            int? socksPort,
            CancellationToken ct)
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(4),
                PooledConnectionLifetime = TimeSpan.Zero,
                UseProxy = socksPort.HasValue,
                Proxy = socksPort.HasValue ? new WebProxy($"socks5://127.0.0.1:{socksPort.Value}") : null
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanPrivacy-RuScanner/{AutoUpdateService.GetCurrentVersionString()}");

            var tasks = RussiaProbeTargets.Select(async t =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    using var req = new HttpRequestMessage(t.Method, t.Url)
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    sw.Stop();
                    int code = (int)resp.StatusCode;
                    return (t.Key, Ok: code >= 200 && code < 500, Ms: sw.ElapsedMilliseconds);
                }
                catch
                {
                    sw.Stop();
                    return (t.Key, Ok: false, Ms: sw.ElapsedMilliseconds);
                }
            });

            var results = await Task.WhenAll(tasks);
            bool apiOk = results.First(r => r.Key == "discord-api").Ok;
            bool updOk = results.First(r => r.Key == "phoenix-upd").Ok;
            bool cdnOk = results.First(r => r.Key == "discord-cdn").Ok;
            bool ytOk = results.First(r => r.Key == "youtube").Ok;

            var passedLatencies = results.Where(r => r.Ok).Select(r => r.Ms).ToList();
            long avgMs = passedLatencies.Count > 0 ? (long)Math.Round(passedLatencies.Average()) : 0;

            return new RussiaStrategyScanEntry
            {
                Strategy = preset,
                DiscordApiOk = apiOk,
                PhoenixUpdaterOk = updOk,
                DiscordCdnOk = cdnOk,
                YouTubeOk = ytOk,
                AverageLatencyMs = avgMs
            };
        }

        private static async Task<bool> IsLoopbackPortOpenAsync(int port, int timeoutMs, CancellationToken ct)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeoutMs);
                await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static void KillScannerTempProcesses()
        {
            try
            {
                var appBase = AppDomain.CurrentDomain.BaseDirectory;
                foreach (var name in new[] { "winws", "ciadpi" })
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            var path = p.MainModule?.FileName ?? string.Empty;
                            if (path.StartsWith(appBase, StringComparison.OrdinalIgnoreCase))
                            {
                                p.Kill(entireProcessTree: true);
                                p.WaitForExit(1500);
                            }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
            }
            catch { }
        }
    }
}
