using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RyanDPI.Models;
using RyanDPI.Services;
using RyanDPI.Vpn;
using Xunit;

namespace RyanPrivacy.Tests
{
    public class RyanPrivacyCoreTests
    {
        // ==================== PHASE 6: STRICT SEMVER UPDATER TESTS ====================

        [Theory]
        [InlineData("v1.2.0", "1.2.0", false)]
        [InlineData("V1.2.0", "1.2.0", false)]
        [InlineData(" 1.2.0+build.42 ", "1.2.0", false)]
        [InlineData("1.2.1", "1.2.0", true)]
        [InlineData("v1.2.1", "1.2.0", true)]
        [InlineData("1.1.9", "1.2.0", false)]
        [InlineData("1.2.0-beta.1", "1.2.0", false)]
        [InlineData("1.2.0", "1.2.0-beta.1", true)]
        [InlineData("1.2.0-beta.2", "1.2.0-beta.1", true)]
        [InlineData("1.2.0-alpha.1", "1.2.0-beta.1", false)]
        [InlineData("2.0.0-rc.1", "1.9.9", true)]
        [InlineData("4.4.5a", "4.4.5", true)]
        [InlineData("v4.4.5a", "4.4.5", true)]
        [InlineData("4.4.5b", "4.4.5a", true)]
        [InlineData("4.4.6", "4.4.5z", true)]
        [InlineData("4.4.5a", "4.4.5a", false)]
        [InlineData("4.4.5", "4.4.5a", false)]
        public void SemVerComparison_HandlesAllEdgeCases(string remote, string installed, bool expectedNewer)
        {
            Assert.Equal(expectedNewer, SemVer.IsRemoteNewer(remote, installed));
        }

        [Fact]
        public void AutoUpdater_LetterHotfixVersioning_UpdatesCleanlyWithoutLooping()
        {
            const string json = """
            {
              "tag_name": "v4.4.5a",
              "name": "RyanPrivacy v4.4.5a",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "RyanPrivacy-Setup-Windows-4.4.5a.exe",
                  "size": 126000000,
                  "browser_download_url": "https://github.com/CallMeRyanYT/RyanPrivacy/releases/download/v4.4.5a/RyanPrivacy-Setup-Windows-4.4.5a.exe"
                }
              ]
            }
            """;

            // 4.4.5 -> 4.4.5a MUST prompt with clean display string "4.4.5a"
            var upgrade = AutoUpdateService.ParseReleaseJson(json, new Version(4, 4, 5), UpdateInstallMode.Installer);
            Assert.True(upgrade.Success);
            Assert.True(upgrade.UpdateAvailable);
            Assert.Equal("4.4.5a", upgrade.LatestVersionDisplay);
            Assert.Equal(new Version(4, 4, 5, 1), upgrade.LatestVersion);

            // Already on 4.4.5a (PE Version 4.4.5.1) -> MUST NOT loop!
            var same = AutoUpdateService.ParseReleaseJson(json, new Version(4, 4, 5, 1), UpdateInstallMode.Installer);
            Assert.True(same.Success);
            Assert.False(same.UpdateAvailable);
            Assert.Equal("4.4.5a", same.CurrentVersionDisplay);

            // Asset version extractor preserves trailing letter
            var assetVer = SemVer.ExtractVersionFromAssetName("RyanPrivacy-Setup-Windows-4.4.5b.exe");
            Assert.True(assetVer.HasValue);
            Assert.Equal("4.4.5b", assetVer!.Value.ToString());
        }

        [Fact]
        public void AutoUpdater_AntiLoopGuard_IgnoresOlderAssetAndDismissedVersion()
        {
            const string json = """
            {
              "tag_name": "v4.0.1",
              "name": "RyanPrivacy v4.0.1",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "RyanPrivacy-Setup-Windows-4.0.0.exe",
                  "size": 42000000,
                  "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.0.1/RyanPrivacy-Setup-Windows-4.0.0.exe"
                }
              ]
            }
            """;

            // Installed 4.0.0 must NOT loop on a release tag v4.0.1 whose Windows Setup asset is still 4.0.0
            var noLoop = AutoUpdateService.ParseReleaseJson(json, new Version(4, 0, 0), UpdateInstallMode.Installer);
            Assert.True(noLoop.Success);
            Assert.False(noLoop.UpdateAvailable);

            // Installed 3.2.2 SHOULD update to 4.0.0 unless dismissed
            var shouldUpdate = AutoUpdateService.ParseReleaseJson(json, new Version(3, 2, 2), UpdateInstallMode.Installer);
            Assert.True(shouldUpdate.Success);
            Assert.True(shouldUpdate.UpdateAvailable);

            var dismissed = AutoUpdateService.ParseReleaseJson(json, new Version(3, 2, 2), UpdateInstallMode.Installer, dismissedVersion: "4.0.0");
            Assert.True(dismissed.Success);
            Assert.False(dismissed.UpdateAvailable);
        }

        // ==================== PHASE 4: WIREGUARD PARSER & COUNTRY DETECTION TESTS ====================

        [Fact]
        public void WireGuardParser_ParsesDualStackKeepaliveAndCommentTags()
        {
            // Synthetic RFC 5737 test data ONLY — zero real keys or endpoints!
            const string sampleConf = """
            [Interface]
            # Key for SyntheticTestNL
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
            Address = 10.2.0.2/32, 2001:db8::2/128
            DNS = 10.2.0.1, 2001:db8::1

            [Peer]
            # NL-FREE#99
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
            AllowedIPs = 0.0.0.0/0, ::/0
            Endpoint = 203.0.113.10:51820
            PersistentKeepalive = 25
            """;

            Assert.True(WireGuardConfigParser.TryParse(sampleConf, "test_nl.conf", out var parsed, out var err), err);
            Assert.NotNull(parsed);
            Assert.Equal("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", parsed!.PrivateKey);
            Assert.Equal("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=", parsed.PublicKey);
            Assert.Equal("203.0.113.10", parsed.EndpointHost);
            Assert.Equal(51820, parsed.EndpointPort);
            Assert.Equal(25, parsed.PersistentKeepalive);
            Assert.True(parsed.HasDualStack);
            Assert.Equal(2, parsed.Addresses.Count);
            Assert.Equal("NL-FREE#99", parsed.DetectedServerTag);

            var (cc, cn, label) = GeoIpCountryDetector.DetectOffline(parsed, "test_nl.conf");
            Assert.Equal("NL", cc);
            Assert.Equal("Netherlands", cn);
            Assert.Equal("NL-FREE#99", label);
        }

        [Fact]
        public void CountryDetector_FallsBackToFilenameWhenCommentMissing()
        {
            const string sampleConf = """
            [Interface]
            PrivateKey = CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC=
            Address = 10.8.0.2/32
            [Peer]
            PublicKey = DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 198.51.100.42:51820
            """;

            Assert.True(WireGuardConfigParser.TryParse(sampleConf, "pl_warsaw.conf", out var parsed, out _));
            var (cc, cn, _) = GeoIpCountryDetector.DetectOffline(parsed!, "pl_warsaw.conf");
            Assert.Equal("PL", cc);
            Assert.Equal("Poland", cn);
        }

        // ==================== PHASE 4: FAILOVER HYSTERESIS & COOLDOWN TESTS ====================

        [Fact]
        public void StandbyFailover_SwitchesOn3DeadProbes_AndRespectsCooldownAndHysteresis()
        {
            var sm = new StandbyFailoverStateMachine
            {
                LatencyThresholdMs = 250,
                FailedProbesThreshold = 3,
                FailbackCooldown = TimeSpan.FromMinutes(12),
                FailbackHysteresisMs = 40
            };

            var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(false, 0, 1, t0).Action);
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(false, 0, 1, t0.AddSeconds(15)).Action);

            var cutover = sm.EvaluateActiveProbe(false, 0, 1, t0.AddSeconds(30));
            Assert.Equal(FailoverAction.SwitchToBackup, cutover.Action);
            Assert.True(cutover.ImmediateCutover);
            Assert.Equal(0, cutover.TargetBackupIndex);
            Assert.True(sm.IsOnBackup);

            // Before 12m cooldown: failback MUST NOT trigger
            Assert.False(sm.IsFailbackProbeDue(t0.AddMinutes(5)));
            Assert.Equal(FailoverAction.None, sm.EvaluatePrimaryFailbackProbe(true, 30, 120, t0.AddMinutes(5)).Action);

            // After 12m cooldown, if primary is only 15ms faster (< 40ms hysteresis), MUST NOT flap!
            var tAfter12m = t0.AddMinutes(13);
            Assert.True(sm.IsFailbackProbeDue(tAfter12m));
            var noFlap = sm.EvaluatePrimaryFailbackProbe(true, 85, 100, tAfter12m);
            Assert.Equal(FailoverAction.None, noFlap.Action);
            Assert.True(sm.IsOnBackup);

            // Next cooldown window: Primary is 45ms faster (>= 40ms hysteresis) -> auto-failback!
            var tAfter25m = tAfter12m.AddMinutes(13);
            var failback = sm.EvaluatePrimaryFailbackProbe(true, 45, 100, tAfter25m);
            Assert.Equal(FailoverAction.FailbackToPrimary, failback.Action);
            Assert.False(sm.IsOnBackup);
        }

        [Fact]
        public void StandbyFailover_SwitchesGracefullyOnLatencySpike()
        {
            var sm = new StandbyFailoverStateMachine { LatencyThresholdMs = 1500, SlowProbesThreshold = 3 };
            var t0 = DateTime.UtcNow;

            // Normal 324ms cold HTTPS probe over cross-Europe WireGuard MUST NOT trigger failover!
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(true, 324, 1, t0).Action);
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(true, 380, 1, t0.AddSeconds(20)).Action);
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(true, 410, 1, t0.AddSeconds(40)).Action);
            Assert.False(sm.IsOnBackup);

            // Sustained severe latency (>1500ms x3) switches gracefully
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(true, 1800, 1, t0.AddSeconds(60)).Action);
            Assert.Equal(FailoverAction.None, sm.EvaluateActiveProbe(true, 1900, 1, t0.AddSeconds(80)).Action);
            var spike = sm.EvaluateActiveProbe(true, 2100, 1, t0.AddSeconds(100));
            Assert.Equal(FailoverAction.SwitchToBackup, spike.Action);
            Assert.False(spike.ImmediateCutover);
        }

        // ==================== PHASE 4: SMART FIREFOX BRIDGE FAIL-CLOSED TESTS ====================

        [Fact]
        public void SmartBridgeStateMachine_EnforcesVmPriorityDebounceAndFailClosed()
        {
            var sm = new SmartBridgeStateMachine { VmRecoveryDebounce = TimeSpan.FromSeconds(5) };
            var t0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

            // 1. VM proxy ONLINE -> routes to VmProxy (local WG stays stopped)
            Assert.Equal(SmartBridgeRouteState.VmProxy, sm.Evaluate(true, true, true, true, t0));

            // 2. Single transient miss stays on VmProxy; 2nd consecutive miss switches to LocalWireGuard
            Assert.Equal(SmartBridgeRouteState.VmProxy, sm.Evaluate(true, false, true, true, t0.AddSeconds(4)));
            Assert.Equal(SmartBridgeRouteState.LocalWireGuard, sm.Evaluate(true, false, true, true, t0.AddSeconds(8)));

            // 3. VM comes back online -> waits 5s debounce before tearing down local WG
            Assert.Equal(SmartBridgeRouteState.LocalWireGuard, sm.Evaluate(true, true, true, true, t0.AddSeconds(12)));
            Assert.Equal(SmartBridgeRouteState.VmProxy, sm.Evaluate(true, true, true, true, t0.AddSeconds(18)));

            // 4. Both VM and local WG unavailable -> STRICT FAIL-CLOSED (never direct!)
            sm.Evaluate(true, false, false, false, t0.AddSeconds(22));
            Assert.Equal(SmartBridgeRouteState.FailClosedReject, sm.Evaluate(true, false, false, false, t0.AddSeconds(26)));
        }

        [Fact]
        public void SingBoxConfigs_ValidateWithOfficialSingBoxCheckBinary()
        {
            var sbExe = RyanVpnController.ResolveSingBoxExePath();
            if (!File.Exists(sbExe)) return; // Skip binary check only if setup_deps.ps1 hasn't been run

            var primaryCfg = new ParsedWireGuardConfig
            {
                PrivateKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                PublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
                Addresses = new List<string> { "10.2.0.2/32", "2001:db8::2/128" },
                DnsServers = new List<string> { "10.2.0.1" },
                AllowedIps = new List<string> { "0.0.0.0/0", "::/0" },
                EndpointHost = "203.0.113.10",
                EndpointPort = 51820,
                PersistentKeepalive = 25
            };
            var backupCfg = new ParsedWireGuardConfig
            {
                PrivateKey = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC=",
                PublicKey = "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD=",
                Addresses = new List<string> { "10.2.0.2/32" },
                DnsServers = new List<string> { "10.2.0.1" },
                AllowedIps = new List<string> { "0.0.0.0/0" },
                EndpointHost = "203.0.113.20",
                EndpointPort = 51820,
                PersistentKeepalive = 25
            };

            var profile = new VpnProfileRecord
            {
                Id = "test_nl",
                DisplayName = "Test NL",
                FailoverStrategy = FailoverStrategy.SeamlessUrlTest,
                BackupProfileIds = new List<string> { "test_nl_bak" }
            };

            var vpnSettings = new VpnSettingsModel
            {
                Mode = VpnTunnelMode.SplitTunnel,
                AllowLanClients = true,
                LanProxyPort = 25344,
                LanAllowedClientIp = "192.168.43.1",
                Ipv6LeakProtection = true,
                Mtu = 1280,
                SplitTunnelApps = DiscordCompatibilityService.BuildSingBoxDiscordProcessNames()
            };

            var configsToVerify = new[]
            {
                SingBoxConfigBuilder.BuildTunConfigJson(vpnSettings, profile, primaryCfg,
                    new List<(string, ParsedWireGuardConfig)> { ("wg-primary", primaryCfg), ("wg-backup-1", backupCfg) },
                    19090, "secret1", lanBindIpv4: "192.168.43.128"),
                SingBoxConfigBuilder.BuildSmartBridgeVmProxyJson(25344, "192.168.43.128", 25344, 19091, "secret2"),
                SingBoxConfigBuilder.BuildSmartBridgeLocalWgJson(25344, primaryCfg, 1280, 19091, "secret3"),
                SingBoxConfigBuilder.BuildSmartBridgeFailClosedJson(25344, 19091, "secret4")
            };

            // Verify LAN share binds strictly to RFC1918 VM IP (never 127.0.0.1) and uses MTU 1280 + Keepalive 25
            Assert.Contains("\"listen\": \"192.168.43.128\"", configsToVerify[0]);
            Assert.Contains("\"mtu\": 1280", configsToVerify[0]);
            Assert.Contains("\"persistent_keepalive_interval\": 25", configsToVerify[0]);
            // Verify VM Proxy bridge config has ZERO wireguard endpoints (1-device safety)
            Assert.DoesNotContain("\"wireguard\"", configsToVerify[1]);
            // Verify Fail-Closed bridge config routes inbound to "reject" (never direct!)
            Assert.Contains("\"action\": \"reject\"", configsToVerify[3]);

            var tmpDir = Path.Combine(Path.GetTempPath(), "rp-sb-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                for (int i = 0; i < configsToVerify.Length; i++)
                {
                    var path = Path.Combine(tmpDir, $"cfg_{i}.json");
                    File.WriteAllText(path, configsToVerify[i]);
                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = sbExe,
                        Arguments = $"check -c \"{path}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    })!;
                    var stdout = p.StandardOutput.ReadToEnd();
                    var stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(8000);
                    Assert.True(p.ExitCode == 0, $"sing-box check failed on cfg_{i}: {stdout} {stderr}");
                }
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        // ==================== PHASE 3 & 5: HARMONY + DISCORD PHOENIX & SCREEN SHARE TESTS ====================

        [Fact]
        public void DiscordPhoenixAndScreenShareSafeMode_AreProperlyEnforced()
        {
            var matchers = DiscordCompatibilityService.BuildProxiFyreDiscordAppMatchers(includeUpdaters: true);
            Assert.Contains("Discord", matchers);
            Assert.Contains("DiscordPhoenix", matchers);
            Assert.Contains("discord-phoenix", matchers);
            Assert.Contains("DiscordDevelopment", matchers);
            Assert.Contains(@"DiscordPhoenix\Update.exe", matchers);

            var sbProcs = DiscordCompatibilityService.BuildSingBoxDiscordProcessNames();
            Assert.Contains("Discord.exe", sbProcs);
            Assert.Contains("discord-phoenix.exe", sbProcs);
            Assert.Contains("DiscordPhoenix.exe", sbProcs);

            // Screen Share Safe Mode ON + TunnelUdp ON -> must NOT inject -a 1 UDP fake packets OR proxy Discord UDP via ciadpi!
            var safeDpi = new RyanDpiSettings
            {
                Region = RegionPreset.Russia,
                Profile = BypassProfile.RussiaTspu,
                TunnelUdp = true,
                DiscordScreenShareSafeMode = true,
                VmVpnHarmonyMode = true,
                BypassLan = false // Harmony mode must override BypassLan to true!
            };

            var args = safeDpi.BuildCiadpiArguments();
            Assert.DoesNotContain(" -a ", args);

            var pfJson = RyanDpiEngineService.BuildProxiFyreConfigJson(safeDpi);
            using var doc = JsonDocument.Parse(pfJson);
            Assert.True(doc.RootElement.GetProperty("bypassLan").GetBoolean());
            var excludes = doc.RootElement.GetProperty("excludes").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("sing-box.exe", excludes);
            Assert.Contains("vmware-vmx", excludes);
            Assert.Contains("VirtualBoxVM", excludes);
            Assert.Contains("RyanPrivacy.exe", excludes);

            // Verify only TCP rule exists when DiscordScreenShareSafeMode=true (UDP media untouched!)
            var proxies = doc.RootElement.GetProperty("proxies").EnumerateArray().ToList();
            Assert.Single(proxies);
            var protos = proxies[0].GetProperty("supportedProtocols").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "TCP" }, protos);

            // Verify STUN 1200B MTU request/response builder
            var req1200 = DiscordCompatibilityService.BuildStunBindingRequest(1200);
            Assert.Equal(1200, req1200.Length);
            var okResp = (byte[])req1200.Clone();
            okResp[0] = 0x01; okResp[1] = 0x01;
            Assert.True(DiscordCompatibilityService.IsValidStunBindingResponse(okResp, req1200));
            okResp[9] ^= 0xFF;
            Assert.False(DiscordCompatibilityService.IsValidStunBindingResponse(okResp, req1200));
        }

        [Fact]
        public void SmartSelfTest_WarnsYellowWhenNoInstanceAndFailsRedWhenAppIsRunning()
        {
            var procs = new[] { "Discord", "DiscordPhoenix" };

            // App NOT running + unreachable -> Yellow Warning ("No Instance"), NOT angry red error
            var noInst = RyanDpiEngineService.BuildSmartUnreachableResult(
                "Discord API", 150, "Connection reset", procs, "Discord", new List<string>());
            Assert.Equal(SelfTestState.Warning, noInst.EffectiveState);
            Assert.Equal("No Instance", noInst.StatusLabel);
            Assert.Contains("No running Discord instance found", noInst.Summary);

            // App IS running + unreachable -> Red Failed ("Blocked") identifying the active running app
            var runningBlocked = RyanDpiEngineService.BuildSmartUnreachableResult(
                "Discord API", 150, "Connection reset", procs, "Discord", new List<string> { "Discord" });
            Assert.Equal(SelfTestState.Failed, runningBlocked.EffectiveState);
            Assert.Equal("Blocked", runningBlocked.StatusLabel);
            Assert.Contains("App running (Discord)", runningBlocked.Summary);
        }

        [Fact]
        public void AutoUpdater_MultiReleaseFallbackAndWebRedirectExtractHighestStableVersion()
        {
            const string releasesJson = """
            [
              {
                "tag_name": "v4.2.0-beta.1",
                "draft": false,
                "prerelease": true,
                "assets": [
                  { "name": "RyanPrivacy-Setup-Windows-4.2.0-beta.1.exe", "size": 50000000, "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.2.0-beta.1/RyanPrivacy-Setup-Windows-4.2.0-beta.1.exe" }
                ]
              },
              {
                "tag_name": "v4.1.1",
                "name": "RyanPrivacy v4.1.1",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/tag/v4.1.1",
                "assets": [
                  { "name": "RyanPrivacy-Setup-Windows-4.1.1.exe", "size": 58000000, "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.1.1/RyanPrivacy-Setup-Windows-4.1.1.exe" }
                ]
              },
              {
                "tag_name": "v4.1.0",
                "draft": false,
                "prerelease": false,
                "assets": []
              }
            ]
            """;

            var res = AutoUpdateService.ParseReleasesListJson(releasesJson, new Version(4, 1, 0), UpdateInstallMode.Installer);
            Assert.True(res.Success);
            Assert.True(res.UpdateAvailable);
            Assert.Equal("v4.1.1", res.LatestVersionTag);
            Assert.Equal("RyanPrivacy-Setup-Windows-4.1.1.exe", res.AssetName);

            // Rate-limit web redirect URL tag extractor
            Assert.Equal("v4.1.1", AutoUpdateService.ExtractTagFromReleaseUrl("https://github.com/CallMeRyanYT/RyanDPI/releases/tag/v4.1.1"));
            Assert.Null(AutoUpdateService.ExtractTagFromReleaseUrl("https://github.com/CallMeRyanYT/RyanDPI/releases"));

            // Anti-file-lock & anti-legacy-relaunch guards
            var dir1 = AutoUpdateService.BuildUniqueUpdateStagingDir(@"C:\Temp\RyanPrivacy-Update", "4.4.2");
            var dir2 = AutoUpdateService.BuildUniqueUpdateStagingDir(@"C:\Temp\RyanPrivacy-Update", "4.4.2");
            Assert.NotEqual(dir1, dir2);
            var innoArgs = AutoUpdateService.BuildInnoSilentUpdateArgs();
            Assert.Contains("/VERYSILENT", innoArgs);
            Assert.Contains("/CLOSEAPPLICATIONS", innoArgs);
            Assert.DoesNotContain("/RESTARTAPPLICATIONS", innoArgs);
        }

        // ==================== HARDENING: ROBLOX TLS FAILOVER, LAN GATE, BACKOFF, FIREWALL DIFF & MODE C ====================

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("127.0.0.1")]
        [InlineData("169.254.70.16")]
        [InlineData("172.19.0.1")]
        [InlineData("0.0.0.0")]
        [InlineData("8.8.8.8")]
        public void SingBoxConfigBuilder_RejectsNonRfc1918OrLoopbackLanBindIp(string? badIp)
        {
            var cfg = new ParsedWireGuardConfig
            {
                PrivateKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                PublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
                Addresses = new List<string> { "10.2.0.2/32" },
                DnsServers = new List<string> { "10.2.0.1" },
                AllowedIps = new List<string> { "0.0.0.0/0" },
                EndpointHost = "203.0.113.10",
                EndpointPort = 51820,
                PersistentKeepalive = null // Missing keepalive must default to 25!
            };
            var prof = new VpnProfileRecord { Id = "nl_primary", DisplayName = "NL Primary" };
            var settings = new VpnSettingsModel { AllowLanClients = true, LanProxyPort = 25344 };

            Assert.Throws<InvalidOperationException>(() =>
                SingBoxConfigBuilder.BuildTunConfigJson(settings, prof, cfg, null, 19090, "sec", lanBindIpv4: badIp));

            // Valid VMware NAT RFC1918 IP succeeds and injects default MTU=1280 + Keepalive=25
            var okJson = SingBoxConfigBuilder.BuildTunConfigJson(settings, prof, cfg, null, 19090, "sec", lanBindIpv4: "192.168.43.128");
            Assert.Contains("\"listen\": \"192.168.43.128\"", okJson);
            Assert.Contains("\"mtu\": 1280", okJson);
            Assert.Contains("\"persistent_keepalive_interval\": 25", okJson);
        }

        [Fact]
        public void StandbyFailover_RobloxTlsGuard_ReturnsToWorkingPrimary_AndSkipsBlockedBackup()
        {
            var sm = new StandbyFailoverStateMachine { LatencyThresholdMs = 250, RobloxFailedProbesThreshold = 2 };
            var t0 = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
            var backups = new[] { "vm_nl_bak" };

            // Suppose we are currently on Backup (e.g., NL-FREE#49) where general connectivity works but Roblox TLS resets
            sm.MarkManualBackupSwitch(0, t0);
            Assert.Equal(FailoverAction.None, sm.EvaluateRobloxTlsProbe(true, false, "vm_nl", "vm_nl_bak", backups, t0.AddSeconds(20)).Action);

            // 2nd consecutive Roblox TLS failure marks vm_nl_bak Roblox-blocked and returns to Primary (vm_nl)
            var backToPrimary = sm.EvaluateRobloxTlsProbe(true, false, "vm_nl", "vm_nl_bak", backups, t0.AddSeconds(40));
            Assert.Equal(FailoverAction.FailbackToPrimary, backToPrimary.Action);
            Assert.False(sm.IsOnBackup);
            Assert.True(sm.IsNodeRobloxBlocked("vm_nl_bak", t0.AddMinutes(1)));

            // Now Primary has a transient latency spike (>1500ms): MUST NOT silently fail over onto Roblox-blocked backup!
            var skip1 = sm.EvaluateActiveProbe(true, 1800, backups, t0.AddMinutes(2));
            var skip2 = sm.EvaluateActiveProbe(true, 1900, backups, t0.AddMinutes(2).AddSeconds(20));
            var skip3 = sm.EvaluateActiveProbe(true, 2000, backups, t0.AddMinutes(2).AddSeconds(40));
            Assert.Equal(FailoverAction.None, skip1.Action);
            Assert.Equal(FailoverAction.None, skip2.Action);
            Assert.Equal(FailoverAction.None, skip3.Action);
            Assert.False(sm.IsOnBackup);

            // If Primary ALSO fails Roblox TLS 2x while Backup is already marked Roblox-blocked, MUST NOT ping-pong!
            Assert.Equal(FailoverAction.None, sm.EvaluateRobloxTlsProbe(true, false, "vm_nl", "vm_nl", backups, t0.AddMinutes(3)).Action);
            Assert.Equal(FailoverAction.None, sm.EvaluateRobloxTlsProbe(true, false, "vm_nl", "vm_nl", backups, t0.AddMinutes(3).AddSeconds(20)).Action);
        }

        [Fact]
        public void RecoveryBackoffPolicy_AndFirewallRuleSyncState_PreventCpuFlapLoops()
        {
            var backoff = new RecoveryBackoffPolicy();
            Assert.Equal(TimeSpan.FromSeconds(3), backoff.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(10), backoff.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(30), backoff.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(30), backoff.NextDelay());
            backoff.Reset();
            Assert.Equal(TimeSpan.FromSeconds(3), backoff.NextDelay());

            var fw = new FirewallRuleSyncState();
            var eps = new[] { ("203.0.113.10", 51820), ("203.0.113.20", 51820) };
            Assert.True(fw.NeedsKillSwitchUpdate(true, @"C:\RyanPrivacy\res\singbox\sing-box.exe", eps));
            fw.MarkKillSwitchApplied(true, @"C:\RyanPrivacy\res\singbox\sing-box.exe", eps);
            // Identical rules (even in reverse endpoint order) must NOT trigger netsh rewrite!
            Assert.False(fw.NeedsKillSwitchUpdate(true, @"C:\RyanPrivacy\res\singbox\sing-box.exe", eps.Reverse()));

            // LAN share rule diff detects VM NAT IP change cleanly
            Assert.True(fw.NeedsLanShareUpdate(true, 25344, "192.168.43.1", "192.168.43.128"));
            fw.MarkLanShareApplied(true, 25344, "192.168.43.1", "192.168.43.128");
            Assert.False(fw.NeedsLanShareUpdate(true, 25344, "192.168.43.1", "192.168.43.128"));
            Assert.True(fw.NeedsLanShareUpdate(true, 25344, "192.168.43.1", "192.168.43.129"));
        }

        [Fact]
        public void ModeCMutualExclusion_EnforcesExclusivityBothWays()
        {
            var s = new VpnSettingsModel { AllowLanClients = true, SmartBridgeEnabled = false };
            var (disabledLan, notice1) = ModeCMutualExclusion.Apply(s, ModeCFeature.HostSmartFirefoxBridge);
            Assert.True(disabledLan);
            Assert.False(s.AllowLanClients);
            Assert.True(s.SmartBridgeEnabled);
            Assert.Contains("Allow LAN Clients", notice1);

            var (disabledBridge, notice2) = ModeCMutualExclusion.Apply(s, ModeCFeature.VmLanProxyShare);
            Assert.True(disabledBridge);
            Assert.True(s.AllowLanClients);
            Assert.False(s.SmartBridgeEnabled);
            Assert.Contains("Smart Firefox Bridge", notice2);
        }

        // ==================== RUSSIA (TSPU) OVERHAUL TESTS ====================

        [Fact]
        public void PathsWithSpacesAndCyrillic_StoreLoadAndSingBoxCheckAndScBinPath_WorkCleanly()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"RyanPrivacy Test KDFX Modes Тест {Guid.NewGuid():N}");
            try
            {
                var store = new VpnProfileStore(tempRoot);
                const string sampleConf = """
                [Interface]
                PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                Address = 10.2.0.2/32
                DNS = 10.2.0.1

                [Peer]
                # NL-FREE#255
                PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                AllowedIPs = 0.0.0.0/0
                Endpoint = 203.0.113.55:51820
                """;

                var (ok, prof, msg) = store.ImportRawConfig(sampleConf, "KDFX Modes Тест.conf");
                Assert.True(ok, msg);
                Assert.NotNull(prof);
                Assert.Equal(VpnProtocolType.WireGuard, prof!.Protocol);
                Assert.True(File.Exists(store.GetProfileConfigPath(prof)));

                // Verify round-trip reload from folder containing spaces + Cyrillic
                var reloaded = new VpnProfileStore(tempRoot);
                reloaded.LoadAndDiscover();
                Assert.Single(reloaded.Settings.Profiles);
                Assert.True(reloaded.TryLoadUnifiedProfile(reloaded.Settings.Profiles[0], out var parsed, out var err), err);
                Assert.Equal("203.0.113.55", parsed!.EndpointHost);

                // Verify CommandRunner.BuildScBinPath quotes paths containing spaces & Cyrillic cleanly
                var scBin = CommandRunner.BuildScBinPath(
                    @"C:\Program Files\RyanPrivacy\RyanPrivacy.exe",
                    "--service-vpn",
                    @"C:\Users\KDFX Modes\AppData\Roaming\RyanPrivacy\");
                Assert.Contains("\\\"C:\\Program Files\\RyanPrivacy\\RyanPrivacy.exe\\\"", scBin);
                Assert.Contains("--service-vpn", scBin);
                Assert.Contains("\\\"C:\\Users\\KDFX Modes\\AppData\\Roaming\\RyanPrivacy\\\"", scBin);
                Assert.DoesNotContain(@"RyanPrivacy\\""", scBin);

                // Verify live sing-box check handles spaces + Cyrillic paths via CommandRunner.RunArgs
                var sbExe = FindSingBoxForTest();
                if (!string.IsNullOrEmpty(sbExe))
                {
                    var cfgPath = Path.Combine(tempRoot, "runtime", "singbox-tun.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
                    var json = SingBoxConfigBuilder.BuildTunConfigJson(
                        new VpnSettingsModel { Mode = VpnTunnelMode.FullTunnel, Mtu = 1280 },
                        prof,
                        parsed.WireGuard!,
                        null,
                        19090,
                        "testsecret");
                    File.WriteAllText(cfgPath, json, new System.Text.UTF8Encoding(false));
                    var res = CommandRunner.RunArgs(sbExe, new[] { "check", "-c", cfgPath }, 10000);
                    Assert.Equal(0, res.ExitCode);
                }
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void DnsSnapshot_SerializationRestoreScriptAndPreserveSecureDnsLogic_WorkCorrectly()
        {
            var snapshot = new DnsSystemSnapshot
            {
                CapturedAtUtc = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc),
                HadWindowsSecureDns = true,
                Adapters = new List<AdapterDnsSnapshot>
                {
                    new()
                    {
                        InterfaceGuid = "{11111111-2222-3333-4444-555555555555}",
                        InterfaceIndex = 12,
                        InterfaceName = "Ethernet Беспроводная сеть",
                        IsUp = true,
                        Ipv4Dhcp = false,
                        Ipv4Servers = new List<string> { "1.1.1.1", "1.0.0.1" },
                        Ipv6Dhcp = true,
                        DohEntries = new List<AdapterDohEntry>
                        {
                            new() { SubKey = @"Doh\1.1.1.1", DohFlags = 1, DohTemplate = "https://cloudflare-dns.com/dns-query" }
                        }
                    }
                }
            };

            // 1. JSON round-trip preserves exact static servers, DHCP flags, and Windows 11 DoH templates
            var json = DnsService.SerializeSnapshot(snapshot);
            var restored = DnsService.DeserializeSnapshot(json);
            Assert.NotNull(restored);
            Assert.True(restored!.HadWindowsSecureDns);
            Assert.Single(restored.Adapters);
            Assert.Equal("https://cloudflare-dns.com/dns-query", restored.Adapters[0].DohEntries[0].DohTemplate);
            Assert.Equal(1, restored.Adapters[0].DohEntries[0].DohFlags);

            // 2. Existing Windows Secure DNS (DoH) detection
            var (hasDoh, summary) = DnsService.DetectExistingWindowsSecureDns(restored.Adapters);
            Assert.True(hasDoh);
            Assert.Contains("cloudflare-dns.com", summary);

            // 3. Preserve Existing Windows Secure DNS (DEFAULT ON) decision matrix
            Assert.True(DnsService.ShouldPreserveExistingSecureDns(preserveExistingSecureDnsSetting: true, hasExistingWindowsSecureDns: true, plainIspDnsPoisoned: false));
            Assert.False(DnsService.ShouldPreserveExistingSecureDns(preserveExistingSecureDnsSetting: true, hasExistingWindowsSecureDns: true, plainIspDnsPoisoned: true));
            Assert.False(DnsService.ShouldPreserveExistingSecureDns(preserveExistingSecureDnsSetting: false, hasExistingWindowsSecureDns: true, plainIspDnsPoisoned: false));
            Assert.False(DnsService.ShouldPreserveExistingSecureDns(preserveExistingSecureDnsSetting: true, hasExistingWindowsSecureDns: false, plainIspDnsPoisoned: false));

            // 4. Restore script uses InterfaceGuid/InterfaceIndex (immune to Cyrillic/spaces) and recreates exact DohTemplate
            var ps = DnsService.BuildRestoreSnapshotPowerShell(restored);
            Assert.Contains("{11111111-2222-3333-4444-555555555555}", ps);
            Assert.Contains("https://cloudflare-dns.com/dns-query", ps);
            Assert.Contains("'1.1.1.1', '1.0.0.1'", ps);
            Assert.DoesNotContain("netsh interface ip set dns \"\"", ps);
        }

        [Fact]
        public void ObfuscatedProtocols_AmneziaWgVlessRealityHysteria2_ParseRoundTripAndPassSingBoxCheck()
        {
            // 1. AmneziaWG .conf parsing & byte-for-byte wire packet round-trip
            const string awgConf = """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
            Address = 10.8.0.2/32
            DNS = 1.1.1.1
            Jc = 4
            Jmin = 40
            Jmax = 70
            S1 = 28
            S2 = 44
            H1 = 123456789
            H2 = 234567890
            H3 = 345678901
            H4 = 456789012

            [Peer]
            # DE-AWG#1
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 198.51.100.10:51820
            """;

            Assert.True(ObfuscatedProtocolParser.TryParseAny(awgConf, "de_awg.conf", out var awgProf, out var awgErr), awgErr);
            Assert.Equal(VpnProtocolType.AmneziaWG, awgProf!.Protocol);
            var awgParams = AmneziaWgParams.FromWireGuardConfig(awgProf.WireGuard!);
            Assert.True(awgParams.IsEnabled);

            // Round-trip Type 1 (148B Initiation) + Jc=4 junk packets + S1=28 prefix + H1 magic
            var wgInit = new byte[148];
            wgInit[0] = 1;
            for (int i = 4; i < wgInit.Length; i++) wgInit[i] = (byte)(i & 0xFF);
            var awgWire1 = AmneziaWgUdpObfuscatorProxy.TransformOutboundPacket(wgInit, awgParams, out var junk);
            Assert.Equal(4, junk.Count);
            Assert.All(junk, j => Assert.InRange(j.Length, 40, 70));
            Assert.Equal(148 + 28, awgWire1.Length);
            Assert.True(AmneziaWgUdpObfuscatorProxy.TryTransformInboundPacket(awgWire1, awgParams, out var decoded1));
            Assert.Equal(wgInit, decoded1);
            // Random junk must be rejected cleanly on inbound
            Assert.False(AmneziaWgUdpObfuscatorProxy.TryTransformInboundPacket(junk[0], awgParams, out _));

            // Round-trip Type 4 (Transport Data) with H4 magic
            var wgData = new byte[80];
            wgData[0] = 4;
            wgData[10] = 0xAB;
            var awgWire4 = AmneziaWgUdpObfuscatorProxy.TransformOutboundPacket(wgData, awgParams, out var junk4);
            Assert.Empty(junk4);
            Assert.True(AmneziaWgUdpObfuscatorProxy.TryTransformInboundPacket(awgWire4, awgParams, out var decoded4));
            Assert.Equal(wgData, decoded4);

            // 2. VLESS + Reality URI parsing
            const string vlessUri =
                "vless://11111111-2222-3333-4444-555555555555@203.0.113.88:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.google.com&fp=chrome&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=0123456789abcdef&type=tcp#NL-Reality";
            Assert.True(ObfuscatedProtocolParser.TryParseAny(vlessUri, "vless.uri", out var vlessProf, out var vlessErr), vlessErr);
            Assert.Equal(VpnProtocolType.VlessReality, vlessProf!.Protocol);
            Assert.Equal("203.0.113.88", vlessProf.EndpointHost);
            Assert.Equal(443, vlessProf.EndpointPort);
            Assert.NotNull(vlessProf.SingBoxOutbound);

            // 3. Hysteria2 URI parsing (hy2:// with salamander obfs)
            const string hy2Uri =
                "hy2://test-pass-123@198.51.100.44:8443?sni=example.com&obfs=salamander&obfs-password=salamander-key&insecure=1&upmbps=50&downmbps=100#FI-Hy2";
            Assert.True(ObfuscatedProtocolParser.TryParseAny(hy2Uri, "hy2.uri", out var hy2Prof, out var hy2Err), hy2Err);
            Assert.Equal(VpnProtocolType.Hysteria2, hy2Prof!.Protocol);
            Assert.Equal("198.51.100.44", hy2Prof.EndpointHost);
            Assert.Equal(8443, hy2Prof.EndpointPort);
            Assert.NotNull(hy2Prof.SingBoxOutbound);

            // 4. Validate BOTH generated TUN configs against real sing-box.exe check!
            var sbExe = FindSingBoxForTest();
            if (!string.IsNullOrEmpty(sbExe))
            {
                var tmpDir = Path.Combine(Path.GetTempPath(), $"ryanprivacy-obfs-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tmpDir);
                try
                {
                    var vlessCfg = Path.Combine(tmpDir, "vless.json");
                    File.WriteAllText(vlessCfg,
                        SingBoxConfigBuilder.BuildTunConfigForObfuscatedOutboundJson(
                            new VpnSettingsModel { Mode = VpnTunnelMode.FullTunnel, Mtu = 1280 },
                            vlessProf.SingBoxOutbound!, vlessProf.EndpointHost, 19090, "sec1"),
                        new System.Text.UTF8Encoding(false));
                    var r1 = CommandRunner.RunArgs(sbExe, new[] { "check", "-c", vlessCfg }, 10000);
                    Assert.True(r1.ExitCode == 0, $"VLESS sing-box check failed: {r1.CombinedOutput}");

                    var hy2Cfg = Path.Combine(tmpDir, "hy2.json");
                    File.WriteAllText(hy2Cfg,
                        SingBoxConfigBuilder.BuildTunConfigForObfuscatedOutboundJson(
                            new VpnSettingsModel { Mode = VpnTunnelMode.FullTunnel, Mtu = 1280 },
                            hy2Prof.SingBoxOutbound!, hy2Prof.EndpointHost, 19090, "sec2"),
                        new System.Text.UTF8Encoding(false));
                    var r2 = CommandRunner.RunArgs(sbExe, new[] { "check", "-c", hy2Cfg }, 10000);
                    Assert.True(r2.ExitCode == 0, $"Hysteria2 sing-box check failed: {r2.CombinedOutput}");
                }
                finally
                {
                    try { Directory.Delete(tmpDir, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void ExternalDpiConflictDetector_FlagsForeignZapretAndIgnoresOwnEngine()
        {
            const string ownEngine = @"C:\Program Files\RyanDPI\engine";

            // 1. Foreign zapret service + foreign winws.exe + WinDivert -> MUST flag conflict!
            var foreignReport = ExternalDpiConflictService.ClassifyConflicts(
                new[]
                {
                    new RunningProcessSnapshot { Pid = 4444, ProcessName = "winws", ExecutablePath = @"C:\zapret-discord-youtube\bin\winws.exe" }
                },
                new[]
                {
                    new ServiceSnapshot { ServiceName = "zapret", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "WinDivert", State = ComponentState.Running }
                },
                ownEngine,
                ownWinWsEngineRunning: false);

            Assert.True(foreignReport.HasConflicts);
            Assert.True(foreignReport.HasExternalDpiConflicts);
            Assert.Contains("zapret", foreignReport.SummaryTools, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Close it manually", foreignReport.BannerMessage);
            Assert.Contains("accurate diagnostics", foreignReport.BannerMessage);

            // 2. RyanPrivacy's OWN staged winws.exe + own WinDivert -> ZERO false positive!
            var ownReport = ExternalDpiConflictService.ClassifyConflicts(
                new[]
                {
                    new RunningProcessSnapshot { Pid = 5555, ProcessName = "winws", ExecutablePath = @"C:\Program Files\RyanDPI\engine\winws\winws.exe" }
                },
                new[]
                {
                    new ServiceSnapshot { ServiceName = "RyanDpiEngine", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "WinDivert", State = ComponentState.Running }
                },
                ownEngine,
                ownWinWsEngineRunning: true);

            Assert.False(ownReport.HasConflicts);
            Assert.Empty(ownReport.DetectedTools);
        }

        [Fact]
        public void ExternalToolDetector_DistinguishesIdleProtonServiceFromActiveTunnelAndNeverDetectsSelf()
        {
            const string ownEngine = @"C:\Program Files\RyanDPI\engine";

            // 1. ProtonVPN Service idle in background (NO ProtonVPN tunnel adapter UP!) -> Present (Idle), NOT Active conflict!
            var idleProton = ExternalDpiConflictService.ClassifyConflicts(
                new[]
                {
                    new RunningProcessSnapshot { Pid = 7001, ProcessName = "ProtonVPNService", ExecutablePath = @"C:\Program Files\Proton\VPN\ProtonVPNService.exe" },
                    // RyanPrivacy's OWN sing-box & ciadpi (even with unreadable LocalSystem path!) -> MUST NEVER be detected!
                    new RunningProcessSnapshot { Pid = 8001, ProcessName = "sing-box", ExecutablePath = string.Empty },
                    new RunningProcessSnapshot { Pid = 8002, ProcessName = "ciadpi", ExecutablePath = string.Empty },
                    new RunningProcessSnapshot { Pid = 8003, ProcessName = "winws", ExecutablePath = @"C:\Program Files\RyanPrivacy\res\winws\winws.exe" }
                },
                new[]
                {
                    new ServiceSnapshot { ServiceName = "ProtonVPN Service", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "RyanDpiEngine", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "RyanPrivacyVpn", State = ComponentState.Running }
                },
                ownEngine,
                ownWinWsEngineRunning: true,
                activeAdapters: new[]
                {
                    new NetworkAdapterSnapshot { Name = "Ethernet", Description = "Realtek PCIe GbE", IsUp = true },
                    new NetworkAdapterSnapshot { Name = "RyanPrivacyTUN", Description = "sing-tun Tunnel", IsUp = true }
                },
                ownRyanDpiEngineRunning: true,
                ownRyanVpnRunning: true);

            Assert.False(idleProton.HasConflicts);
            Assert.Single(idleProton.DetectedTools);
            Assert.Equal("Proton VPN (External App)", idleProton.DetectedTools[0].ToolName);
            Assert.False(idleProton.DetectedTools[0].IsActive);
            Assert.Equal("PRESENT (IDLE)", idleProton.DetectedTools[0].StatusBadge);
            Assert.Contains("standby", idleProton.DetectedTools[0].Detail, StringComparison.OrdinalIgnoreCase);

            // 2. When standalone ProtonVPN tunnel adapter IS actually UP -> flagged as ACTIVE conflict!
            var activeProton = ExternalDpiConflictService.ClassifyConflicts(
                new[]
                {
                    new RunningProcessSnapshot { Pid = 7001, ProcessName = "ProtonVPNService", ExecutablePath = @"C:\Program Files\Proton\VPN\ProtonVPNService.exe" }
                },
                new[]
                {
                    new ServiceSnapshot { ServiceName = "ProtonVPN Service", State = ComponentState.Running }
                },
                ownEngine,
                ownWinWsEngineRunning: false,
                activeAdapters: new[]
                {
                    new NetworkAdapterSnapshot { Name = "ProtonVPN", Description = "ProtonVPN Tunnel", IsUp = true }
                });

            Assert.True(activeProton.HasConflicts);
            Assert.True(activeProton.HasExternalVpnConflicts);
            Assert.Single(activeProton.DetectedTools);
            Assert.True(activeProton.DetectedTools[0].IsActive);
            Assert.Equal("ACTIVE", activeProton.DetectedTools[0].StatusBadge);
        }

        [Fact]
        public void RussiaTspuStrategyMatrix_EnforcesScreenShareSafeAndHarmonyAndPreservesTurkeyPreset()
        {
            var matrix = RussiaTspuStrategyService.GetRussiaStrategyMatrix();
            Assert.True(matrix.Count >= 8);
            Assert.Contains(matrix, p => p.Engine == RussiaDpiEngine.KernelWinWs);
            Assert.Contains(matrix, p => p.Engine == RussiaDpiEngine.ByeDpi);

            var ruSettings = new RyanDpiSettings();
            ruSettings.ApplyRegionPreset(RegionPreset.Russia);
            Assert.Equal(RussiaDpiEngine.KernelWinWs, ruSettings.RussiaEngine);
            Assert.True(ruSettings.UsesKernelWinWsEngine);
            Assert.True(ruSettings.PreserveExistingSecureDns);

            // Verify WinWS arguments: full Russia Discord RTC (TCP 2053/2083/2087/2096/8443 + UDP 19294-19344,50000-65535),
            // real --dpi-desync-fake-discord & --dpi-desync-fake-stun, DTLS n3 cutoff, and Harmony Mode (UDP 51820 & 50050 excluded!)
            var preset = RussiaTspuStrategyService.FindPresetOrDefault("ru-winws-multisplit-badseq");
            var wsArgs = RussiaTspuStrategyService.BuildWinWsArguments(
                preset,
                @"C:\Program Files\RyanDPI\engine\winws",
                ruSettings,
                localWireGuardPortsOverride: new[] { 51820, 50050 });
            var joined = string.Join(" ", wsArgs);

            Assert.Contains("--wf-tcp=80,443,2053,2083,2087,2096,8443", joined);
            Assert.Contains("--filter-tcp=443,2053,2083,2087,2096,8443", joined);
            Assert.Contains("19294-19344", joined);
            Assert.Contains("50000-50049,50051-51819,51821-65535", joined);
            Assert.DoesNotContain("51820", joined);
            Assert.Contains("--filter-l7=discord,stun", joined);
            Assert.Contains("--dpi-desync-fake-discord=", joined);
            Assert.Contains("--dpi-desync-fake-stun=", joined);
            Assert.Contains("--dpi-desync-any-protocol=1", joined);
            Assert.Contains("--dpi-desync-cutoff=n3", joined);
            Assert.Contains("--dpi-desync-cutoff=n2", joined);

            // Verify 5th strict TSPU TS preset builds cleanly
            var tsPreset = RussiaTspuStrategyService.FindPresetOrDefault("ru-winws-fake-ts-multisplit");
            var tsJoined = string.Join(" ", RussiaTspuStrategyService.BuildWinWsArguments(tsPreset, @"C:\Program Files\RyanPrivacy\res\winws", ruSettings));
            Assert.Contains("--dpi-desync-fooling=ts", tsJoined);

            // Regression check: Turkey BTK preset stays 100% untouched on ByeDPI + -T 2!
            var trSettings = new RyanDpiSettings();
            trSettings.ApplyRegionPreset(RegionPreset.Turkey);
            Assert.False(trSettings.UsesKernelWinWsEngine);
            var trArgs = trSettings.BuildCiadpiArguments();
            Assert.Contains("-T 2", trArgs);
            Assert.Contains("--tlsrec 1+s --mod-http=h,d", trArgs);
            Assert.DoesNotContain("-a 1", trArgs);
        }

        // ==================== READ-ONLY CONFLICT NOTICE, ORPHANED SERVICE & WINDIVERT SAFETY TESTS ====================

        [Fact]
        public void ReadOnlyConflictNotice_DetectsForeignDpiAndVpnWithoutTouchingOwnBinaries()
        {
            const string ownEngine = @"C:\Program Files\RyanDPI\engine";

            var report = ExternalDpiConflictService.ClassifyConflicts(
                new[]
                {
                    new RunningProcessSnapshot { Pid = 101, ProcessName = "winws", ExecutablePath = @"C:\Program Files\RyanDPI\engine\winws\winws.exe" },
                    new RunningProcessSnapshot { Pid = 202, ProcessName = "sing-box", ExecutablePath = @"C:\Program Files\RyanDPI\engine\singbox\sing-box.exe" },
                    new RunningProcessSnapshot { Pid = 303, ProcessName = "warp-svc", ExecutablePath = @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-svc.exe" },
                    new RunningProcessSnapshot { Pid = 404, ProcessName = "goodbyedpi", ExecutablePath = @"C:\GoodbyeDPI\goodbyedpi.exe" }
                },
                new[]
                {
                    new ServiceSnapshot { ServiceName = "RyanDpiEngine", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "RyanPrivacyVpn", State = ComponentState.Running },
                    new ServiceSnapshot { ServiceName = "CloudflareWARP", State = ComponentState.Running }
                },
                ownEngine,
                ownWinWsEngineRunning: true,
                activeAdapters: new[]
                {
                    new NetworkAdapterSnapshot { Name = "CloudflareWARP", Description = "Cloudflare WARP Tunnel", IsUp = true }
                });

            Assert.True(report.HasConflicts);
            Assert.True(report.HasExternalDpiConflicts);
            Assert.True(report.HasExternalVpnConflicts);
            Assert.Contains("GoodbyeDPI", report.SummaryTools, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Cloudflare WARP", report.SummaryTools, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RyanDpiEngine", report.SummaryTools, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sing-box", report.SummaryTools, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void PdmScrubVerification_InPlaceBinariesAndZeroLegacyShellTriggers()
        {
            // Engine binaries MUST resolve directly in-place under AppBaseDir\res\... (never copied into engine\)
            Assert.Contains(Path.Combine("res", "winws", "winws.exe"), RyanDpiEngineService.EngineWinWsExe);
            Assert.Contains(Path.Combine("res", "byedpi", "ciadpi.exe"), RyanDpiEngineService.EngineCiadpiExe);
            Assert.Contains(Path.Combine("res", "proxifyre", "ProxiFyre.exe"), RyanDpiEngineService.EngineProxiFyreExe);
            Assert.Contains(Path.Combine("res", "dnscrypt-proxy", "dnscrypt-proxy.exe"), RyanDpiEngineService.EngineDnsCryptExe);

            // Runtime config files live cleanly in ProgramData\RyanPrivacy\runtime (never mixing binaries)
            Assert.Contains(Path.Combine("RyanPrivacy", "runtime"), RyanDpiEngineService.RuntimeDataDir);
        }

        [Fact]
        public void InstallHealth_NativeProxiFyrePolicyCheckAndProtection_DetectsUntrustedAcesCleanly()
        {
            // Verify CheckProxiFyrePolicyExact catches an unprotected user-writable folder (Users/Authenticated Users write access)
            var tmpDir = Path.Combine(Path.GetTempPath(), $"rp_pf_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            var fakeExe = Path.Combine(tmpDir, "ProxiFyre.exe");
            File.WriteAllText(fakeExe, "stub");
            try
            {
                var (checkedOk, isProtected, reason) = InstallHealthService.CheckProxiFyrePolicyExact(fakeExe);
                Assert.True(checkedOk);
                Assert.False(isProtected);
                Assert.NotEmpty(reason);
                // Must NEVER falsely blame C:\ for stock Windows S-1-5-11 AppendData!
                Assert.DoesNotContain("'C:\\' grants", reason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void OrphanedServiceGuard_ExitsCleanlyWhenHostOrWorkerBinaryIsDeletedOrQuarantined()
        {
            var tmpHost = Path.Combine(Path.GetTempPath(), $"rp_host_{Guid.NewGuid():N}.exe");
            var tmpWorker = Path.Combine(Path.GetTempPath(), $"rp_winws_{Guid.NewGuid():N}.exe");
            try
            {
                File.WriteAllText(tmpHost, "stub");
                File.WriteAllText(tmpWorker, "stub");

                Assert.False(WindowsServiceHost.ShouldExitBecauseHostBinaryMissing(tmpHost, tmpWorker));
                Assert.False(WindowsServiceHost.ShouldExitBecauseHostBinaryMissing(tmpHost, null));

                // Simulate AV quarantine removing RyanPrivacy.exe -> MUST immediately signal clean exit!
                File.Delete(tmpHost);
                Assert.True(WindowsServiceHost.ShouldExitBecauseHostBinaryMissing(tmpHost, tmpWorker));

                // Recreate host but delete winws.exe -> MUST signal clean exit!
                File.WriteAllText(tmpHost, "stub");
                File.Delete(tmpWorker);
                Assert.True(WindowsServiceHost.ShouldExitBecauseHostBinaryMissing(tmpHost, tmpWorker));
            }
            finally
            {
                try { if (File.Exists(tmpHost)) File.Delete(tmpHost); } catch { }
                try { if (File.Exists(tmpWorker)) File.Delete(tmpWorker); } catch { }
            }
        }

        [Fact]
        public void ServiceStartPolicy_AutoStartsTurkeyAndKeepsRussiaWinWsClean_AndProtectsForeignWinDivert()
        {
            var defaults = new RyanDpiSettings();
            Assert.True(defaults.StartWithWindows);
            Assert.True(defaults.PreserveExistingSecureDns);
            Assert.Equal(ServiceControlHelper.SERVICE_AUTO_START, ServiceControlHelper.ComputeDesiredStartType(defaults.StartWithWindows));
            Assert.Equal(ServiceControlHelper.SERVICE_DEMAND_START, ServiceControlHelper.ComputeDesiredStartType(false));

            // Turkey preset stays AUTO_START across reboots; Russia Kernel WinWS stays clean in-session (StartWithWindows=false)
            var tr = new RyanDpiSettings();
            tr.ApplyRegionPreset(RegionPreset.Turkey);
            Assert.True(tr.StartWithWindows);

            var ru = new RyanDpiSettings();
            ru.ApplyRegionPreset(RegionPreset.Russia);
            Assert.False(ru.StartWithWindows);

            // WinDivert driver MUST ONLY be stopped when our own winws exited AND no foreign consumer owns it
            Assert.True(ServiceControlHelper.ShouldStopWinDivertDriver(ownWinWsStopped: true, hasForeignWinDivertOwner: false, ComponentState.Running));
            Assert.False(ServiceControlHelper.ShouldStopWinDivertDriver(ownWinWsStopped: true, hasForeignWinDivertOwner: true, ComponentState.Running));
            Assert.False(ServiceControlHelper.ShouldStopWinDivertDriver(ownWinWsStopped: false, hasForeignWinDivertOwner: false, ComponentState.Running));
            Assert.False(ServiceControlHelper.ShouldStopWinDivertDriver(ownWinWsStopped: true, hasForeignWinDivertOwner: false, ComponentState.Stopped));
        }

        [Fact]
        public void ProxiFyreStartupFix_UsesImmediateAutoStartWithNsiDependencyAndAutoRecoversStoppedRouter()
        {
            // ProxiFyreService MUST NEVER use Windows Delayed-Auto (which holds boot startup back ~2 minutes!)
            Assert.False(ServiceControlHelper.ComputeProxiFyreDelayedAutoStart(startWithWindows: true));
            Assert.False(ServiceControlHelper.ComputeProxiFyreDelayedAutoStart(startWithWindows: false));

            // ProxiFyreService MUST explicitly wait on NDISRD + nsi + RyanDpiEngine in SCM boot ordering
            Assert.Contains("NDISRD", RyanDpiEngineService.RouterServiceDependencies);
            Assert.Contains("nsi", RyanDpiEngineService.RouterServiceDependencies);
            Assert.Contains("RyanDpiEngine", RyanDpiEngineService.RouterServiceDependencies);

            // Dependency matcher catches legacy services missing 'nsi' so InstallHealthService auto-migrates them
            Assert.False(ServiceControlHelper.HasMatchingDependencies(
                new[] { "NDISRD", "RyanDpiEngine" },
                RyanDpiEngineService.RouterServiceDependencies));
            Assert.True(ServiceControlHelper.HasMatchingDependencies(
                new[] { "ryandpiengine", "NDISRD", "NSI" },
                RyanDpiEngineService.RouterServiceDependencies));

            // Startup self-heal gate: auto-starts router when engine booted active but router is stopped or START_PENDING
            Assert.True(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: true, usesKernelWinWsEngine: false,
                engineState: ComponentState.Running, routerState: ComponentState.Stopped, routerStartPending: false));
            Assert.True(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: true, usesKernelWinWsEngine: false,
                engineState: ComponentState.Running, routerState: ComponentState.Stopped, routerStartPending: true));

            // MUST NOT auto-start if user paused RyanDPI (Engine=Stopped), already Running, Russia Kernel WinWS, or auto-start OFF
            Assert.False(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: true, usesKernelWinWsEngine: false,
                engineState: ComponentState.Stopped, routerState: ComponentState.Stopped, routerStartPending: false));
            Assert.False(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: true, usesKernelWinWsEngine: false,
                engineState: ComponentState.Running, routerState: ComponentState.Running, routerStartPending: false));
            Assert.False(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: true, usesKernelWinWsEngine: true,
                engineState: ComponentState.Running, routerState: ComponentState.Stopped, routerStartPending: false));
            Assert.False(RyanDpiEngineService.ShouldAutoRecoverRouterOnStartup(
                startWithWindows: false, usesKernelWinWsEngine: false,
                engineState: ComponentState.Running, routerState: ComponentState.Stopped, routerStartPending: false));

            // Hotfix version ordering check: 4.4.5c > 4.4.5b > 4.4.5a > 4.4.5
            Assert.True(SemVer.IsRemoteNewer("v4.4.5c", "4.4.5b"));
            Assert.True(SemVer.IsRemoteNewer("v4.4.5c", "4.4.5"));
            Assert.False(SemVer.IsRemoteNewer("v4.4.5c", "4.4.5c"));

            // Live read-only Win32 SCM P/Invoke verification against built-in Windows 'nsi' service
            var nsiDeps = ServiceControlHelper.QueryServiceDependencies("nsi");
            Assert.Contains(nsiDeps, d => d.Equals("nsiproxy", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(nsiDeps, d => d.Equals("rpcss", StringComparison.OrdinalIgnoreCase));
            Assert.False(ServiceControlHelper.QueryServiceDelayedAutoStart("nsi"));
            Assert.False(ServiceControlHelper.IsServiceStartPending("nsi"));
        }

        [Fact]
        public async Task BrazilUsqueSocks5Bridge_FallsBackToPsiphonTcpWhenMasqueHandshakeInProgress()
        {
            // Spin up a minimal mock Psiphon SOCKS5 server that accepts CONNECT and echoes "US-OK"
            var mockPsiphon = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            mockPsiphon.Start();
            int psiphonPort = ((System.Net.IPEndPoint)mockPsiphon.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(5000);
            var acceptTask = Task.Run(async () =>
            {
                using var c = await mockPsiphon.AcceptTcpClientAsync(cts.Token);
                var s = c.GetStream();
                var buf = new byte[64];
                await s.ReadAsync(buf, 0, 3, cts.Token); // greeting
                await s.WriteAsync(new byte[] { 0x05, 0x00 }, cts.Token);
                await s.ReadAsync(buf, 0, 10, cts.Token); // CONNECT
                await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80 }, cts.Token);
                await s.WriteAsync("US-OK"u8.ToArray(), cts.Token);
            }, cts.Token);

            // Pick a free bridge port and an intentionally dead primary usque port
            int bridgePort;
            using (var tmp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tmp.Start();
                bridgePort = ((System.Net.IPEndPoint)tmp.LocalEndpoint).Port;
            }

            using var bridge = new UsqueSocks5Bridge(
                listenPort: bridgePort,
                upstreamPort: 1, // unreachable primary simulating usque still handshaking
                fallbackTcpPort: psiphonPort,
                isPrimaryHealthy: () => false,
                isFallbackReady: () => true);
            bridge.Start();
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync(System.Net.IPAddress.Loopback, bridgePort, cts.Token);
                var ns = client.GetStream();
                await ns.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token);
                var greet = new byte[2];
                await ns.ReadExactlyAsync(greet, cts.Token);
                Assert.Equal(0x05, greet[0]);
                Assert.Equal(0x00, greet[1]);

                await ns.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 1, 1, 1, 1, 0x01, 0xBB }, cts.Token);
                var rep = new byte[10];
                await ns.ReadExactlyAsync(rep, cts.Token);
                Assert.Equal(0x00, rep[1]);

                var payload = new byte[5];
                await ns.ReadExactlyAsync(payload, cts.Token);
                Assert.Equal("US-OK", System.Text.Encoding.ASCII.GetString(payload));
                await acceptTask;
            }
            finally
            {
                bridge.Stop();
                mockPsiphon.Stop();
            }
        }

        private static string? FindSingBoxForTest()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6 && dir != null; i++)
            {
                var cand = Path.Combine(dir, "src", "RyanDPI", "Resources", "singbox", "sing-box.exe");
                if (File.Exists(cand)) return cand;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
        }
    }
}
