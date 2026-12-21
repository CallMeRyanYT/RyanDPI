using System.Text.Json;
using System.Text.Json.Serialization;

namespace RyanDPI.Vpn
{
    /// <summary>
    /// Generates schema-validated sing-box v1.12+/v1.14+ JSON configurations for:
    /// - Mode A: Full Tunnel (Windows TUN + dual-stack WireGuard + optional LAN SOCKS5 share + Clash API)
    /// - Mode B: Per-App Split Tunnel (process_name / process_path rules + Discord/Phoenix preset)
    /// - Mode C: Userspace Smart Firefox Bridge (127.0.0.1:25344, NO TUN, VM Proxy / Local WG / Fail-Closed Reject)
    /// - Seamless urltest failover (interrupt_exist_connections=false) & Single-Session Standby (only 1 endpoint active)
    /// </summary>
    public static class SingBoxConfigBuilder
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string BuildTunConfigJson(
            VpnSettingsModel vpnSettings,
            VpnProfileRecord primaryProfile,
            ParsedWireGuardConfig activeConfig,
            List<(string Tag, ParsedWireGuardConfig Config)>? urlTestGroupNodes,
            int clashApiPort,
            string clashApiSecret,
            string? lanBindIpv4 = null,
            Dictionary<string, (string Host, int Port)>? wireguardEndpointOverrides = null)
        {
            int effectiveMtu = ClampMtu(vpnSettings.Mtu, activeConfig.Mtu);
            bool useUrlTest = primaryProfile.FailoverStrategy == FailoverStrategy.SeamlessUrlTest &&
                              urlTestGroupNodes != null && urlTestGroupNodes.Count > 1;

            var endpoints = new List<object>();
            var groupOutboundTags = new List<string>();

            if (useUrlTest && urlTestGroupNodes != null)
            {
                foreach (var (tag, cfg) in urlTestGroupNodes)
                {
                    (string Host, int Port)? epOverride = (wireguardEndpointOverrides != null && wireguardEndpointOverrides.TryGetValue(tag, out var ov)) ? ov : null;
                    endpoints.Add(BuildWireGuardEndpoint(tag, cfg, ClampMtu(vpnSettings.Mtu, cfg.Mtu), detour: "direct-wg", endpointOverride: epOverride));
                    groupOutboundTags.Add(tag);
                }
            }
            else
            {
                (string Host, int Port)? epOverride = (wireguardEndpointOverrides != null && wireguardEndpointOverrides.TryGetValue("wg-active", out var ov)) ? ov : null;
                endpoints.Add(BuildWireGuardEndpoint("wg-active", activeConfig, effectiveMtu, detour: "direct-wg", endpointOverride: epOverride));
            }

            string mainVpnTag = useUrlTest ? "proxy-auto" : "wg-active";

            var outbounds = new List<object>();
            if (useUrlTest)
            {
                outbounds.Add(new Dictionary<string, object>
                {
                    ["type"] = "urltest",
                    ["tag"] = "proxy-auto",
                    ["outbounds"] = groupOutboundTags,
                    ["url"] = "https://www.gstatic.com/generate_204",
                    ["interval"] = $"{Math.Clamp(primaryProfile.UrlTestIntervalSeconds, 15, 600)}s",
                    ["tolerance"] = Math.Clamp(primaryProfile.UrlTestToleranceMs, 10, 500),
                    ["interrupt_exist_connections"] = false
                });
            }
            outbounds.Add(new Dictionary<string, object>
            {
                ["type"] = "direct",
                ["tag"] = "direct"
            });
            // Non-empty direct outbound for WireGuard ClientBind detour (sing-box 1.12+ rejects empty direct detours;
            // using ClientBind avoids StdNetBind's `listen udp6 [::]` WSAEINVAL on IPv6-disabled Windows NICs!)
            outbounds.Add(new Dictionary<string, object>
            {
                ["type"] = "direct",
                ["tag"] = "direct-wg",
                ["connect_timeout"] = "10s"
            });

            // Determine DNS server inside WireGuard tunnel (first IPv4 DNS from .conf, fallback 1.1.1.1)
            var vpnDnsIp = activeConfig.DnsServers.FirstOrDefault(d => !d.Contains(':')) ?? "1.1.1.1";

            // TUN addresses: always dual-stack when IPv6 leak protection is enabled or profile supports IPv6
            var tunAddrs = (vpnSettings.Ipv6LeakProtection || activeConfig.HasDualStack)
                ? new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" }
                : new[] { "172.19.0.1/30" };

            var inbounds = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["type"] = "tun",
                    ["tag"] = "tun-in",
                    ["interface_name"] = "RyanPrivacyTUN",
                    ["address"] = tunAddrs,
                    ["mtu"] = effectiveMtu,
                    ["auto_route"] = true,
                    ["strict_route"] = true,
                    ["stack"] = "mixed"
                }
            };

            var routeRules = new List<object>
            {
                new Dictionary<string, object> { ["action"] = "sniff" },
                new Dictionary<string, object> { ["protocol"] = "dns", ["action"] = "hijack-dns" }
            };

            // Optional Mode C (Inside VM): Allow LAN Clients no-auth SOCKS5 inbound bound strictly to valid RFC1918 LAN IP
            if (vpnSettings.AllowLanClients)
            {
                int lanPort = vpnSettings.LanProxyPort is > 1024 and <= 65535 ? vpnSettings.LanProxyPort : 25344;
                if (!IsValidRfc1918LanBindIp(lanBindIpv4))
                {
                    throw new InvalidOperationException(
                        $"Refusing to bind VM LAN Proxy Share to invalid/non-RFC1918 IP '{lanBindIpv4 ?? "<null>"}' (127.0.0.1, 169.254.x.x, and 0.0.0.0 fallback are forbidden).");
                }
                string listenIp = lanBindIpv4!.Trim();
                inbounds.Add(new Dictionary<string, object>
                {
                    ["type"] = "socks",
                    ["tag"] = "lan-socks-in",
                    ["listen"] = listenIp,
                    ["listen_port"] = lanPort
                });

                var allowedCidrs = BuildAllowedLanSourceCidrs(vpnSettings.LanAllowedClientIp);
                routeRules.Add(new Dictionary<string, object>
                {
                    ["inbound"] = new[] { "lan-socks-in" },
                    ["source_ip_cidr"] = allowedCidrs,
                    ["outbound"] = mainVpnTag
                });
                // Fail-closed: reject any non-RFC1918 / non-allowlisted client attempting to reach LAN SOCKS5
                routeRules.Add(new Dictionary<string, object>
                {
                    ["inbound"] = new[] { "lan-socks-in" },
                    ["action"] = "reject"
                });
            }

            // IPv6 Leak Protection: if user enabled IPv6 Leak Protection on an IPv4-only WireGuard profile,
            // reject IPv6 outright so traffic never leaks via ISP IPv6!
            if (vpnSettings.Ipv6LeakProtection && !activeConfig.HasDualStack)
            {
                routeRules.Add(new Dictionary<string, object>
                {
                    ["ip_cidr"] = new[] { "::/0" },
                    ["action"] = "reject"
                });
            }

            routeRules.Add(new Dictionary<string, object>
            {
                ["ip_is_private"] = true,
                ["outbound"] = "direct"
            });

            string finalOutbound;
            string finalDnsServer;

            if (vpnSettings.Mode == VpnTunnelMode.SplitTunnel && vpnSettings.SplitTunnelApps.Count > 0)
            {
                var procNames = new List<string>();
                var procPaths = new List<string>();
                foreach (var app in vpnSettings.SplitTunnelApps)
                {
                    var trimmed = app?.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    if (trimmed.Contains('\\') || trimmed.Contains('/'))
                    {
                        procPaths.Add(trimmed);
                    }
                    else
                    {
                        var exe = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".exe";
                        procNames.Add(exe);
                    }
                }

                if (procNames.Count > 0)
                {
                    routeRules.Add(new Dictionary<string, object>
                    {
                        ["process_name"] = procNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        ["outbound"] = mainVpnTag
                    });
                }
                if (procPaths.Count > 0)
                {
                    routeRules.Add(new Dictionary<string, object>
                    {
                        ["process_path"] = procPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        ["outbound"] = mainVpnTag
                    });
                }

                finalOutbound = "direct";
                finalDnsServer = "local-dns";
            }
            else
            {
                finalOutbound = mainVpnTag;
                finalDnsServer = "vpn-dns";
            }

            bool allPeerHostsAreIps = useUrlTest && urlTestGroupNodes != null
                ? urlTestGroupNodes.All(n => System.Net.IPAddress.TryParse(n.Config.EndpointHost, out _))
                : System.Net.IPAddress.TryParse(activeConfig.EndpointHost, out _);
            string defaultDomainResolver = (finalDnsServer == "vpn-dns" && allPeerHostsAreIps)
                ? "vpn-dns"
                : "local-dns";

            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object>
                {
                    ["level"] = "info",
                    ["timestamp"] = true
                },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["dns"] = new Dictionary<string, object>
                {
                    ["servers"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["tag"] = "vpn-dns",
                            ["type"] = "udp",
                            ["server"] = vpnDnsIp,
                            ["detour"] = mainVpnTag
                        },
                        new Dictionary<string, object>
                        {
                            ["tag"] = "local-dns",
                            ["type"] = "udp",
                            ["server"] = "1.1.1.1"
                        }
                    },
                    ["final"] = finalDnsServer
                },
                ["inbounds"] = inbounds,
                ["endpoints"] = endpoints,
                ["outbounds"] = outbounds,
                ["route"] = new Dictionary<string, object>
                {
                    ["auto_detect_interface"] = true,
                    ["default_domain_resolver"] = defaultDomainResolver,
                    ["rules"] = routeRules,
                    ["final"] = finalOutbound
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        /// <summary>
        /// Smart Firefox Bridge -> VM LAN Proxy (127.0.0.1:25344 -> VM_LAN_IP:25344).
        /// ZERO local WireGuard outbound so 1-device accounts (Proton Free) never conflict!
        /// </summary>
        public static string BuildSmartBridgeVmProxyJson(
            int localPort,
            string vmHost,
            int vmPort,
            int clashApiPort,
            string clashApiSecret)
        {
            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["level"] = "info", ["timestamp"] = true },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "firefox-bridge-in",
                        ["listen"] = "127.0.0.1",
                        ["listen_port"] = localPort
                    }
                },
                ["outbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "vm-proxy",
                        ["server"] = vmHost,
                        ["server_port"] = vmPort,
                        ["version"] = "5"
                    }
                },
                ["route"] = new Dictionary<string, object>
                {
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["inbound"] = new[] { "firefox-bridge-in" },
                            ["outbound"] = "vm-proxy"
                        }
                    },
                    ["final"] = "vm-proxy"
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        /// <summary>
        /// Builds a schema-validated sing-box 1.14+ TUN config for Russia-surviving obfuscated protocols
        /// (VLESS + Reality, Hysteria2) with full Mode A/B/LAN Share/IPv6 Leak Protection support!
        /// </summary>
        public static string BuildTunConfigForObfuscatedOutboundJson(
            VpnSettingsModel vpnSettings,
            Dictionary<string, object> customOutbound,
            string serverHost,
            int clashApiPort,
            string clashApiSecret,
            string? lanBindIpv4 = null)
        {
            int effectiveMtu = ClampMtu(vpnSettings.Mtu, null);
            var outboundCopy = new Dictionary<string, object>(customOutbound)
            {
                ["tag"] = "proxy-active"
            };

            var outbounds = new List<object>
            {
                outboundCopy,
                new Dictionary<string, object> { ["type"] = "direct", ["tag"] = "direct" }
            };

            var tunAddrs = vpnSettings.Ipv6LeakProtection
                ? new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" }
                : new[] { "172.19.0.1/30" };

            var inbounds = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["type"] = "tun",
                    ["tag"] = "tun-in",
                    ["interface_name"] = "RyanPrivacyTUN",
                    ["address"] = tunAddrs,
                    ["mtu"] = effectiveMtu,
                    ["auto_route"] = true,
                    ["strict_route"] = true,
                    ["stack"] = "mixed"
                }
            };

            var routeRules = new List<object>
            {
                new Dictionary<string, object> { ["action"] = "sniff" },
                new Dictionary<string, object> { ["protocol"] = "dns", ["action"] = "hijack-dns" }
            };

            if (vpnSettings.AllowLanClients)
            {
                int lanPort = vpnSettings.LanProxyPort is > 1024 and <= 65535 ? vpnSettings.LanProxyPort : 25344;
                if (!IsValidRfc1918LanBindIp(lanBindIpv4))
                {
                    throw new InvalidOperationException(
                        $"Refusing to bind VM LAN Proxy Share to invalid/non-RFC1918 IP '{lanBindIpv4 ?? "<null>"}'.");
                }
                inbounds.Add(new Dictionary<string, object>
                {
                    ["type"] = "socks",
                    ["tag"] = "lan-socks-in",
                    ["listen"] = lanBindIpv4!.Trim(),
                    ["listen_port"] = lanPort
                });
                routeRules.Add(new Dictionary<string, object>
                {
                    ["inbound"] = new[] { "lan-socks-in" },
                    ["source_ip_cidr"] = BuildAllowedLanSourceCidrs(vpnSettings.LanAllowedClientIp),
                    ["outbound"] = "proxy-active"
                });
                routeRules.Add(new Dictionary<string, object>
                {
                    ["inbound"] = new[] { "lan-socks-in" },
                    ["action"] = "reject"
                });
            }

            routeRules.Add(new Dictionary<string, object>
            {
                ["ip_is_private"] = true,
                ["outbound"] = "direct"
            });

            string finalOutbound;
            string finalDnsServer;
            if (vpnSettings.Mode == VpnTunnelMode.SplitTunnel && vpnSettings.SplitTunnelApps.Count > 0)
            {
                var procNames = new List<string>();
                var procPaths = new List<string>();
                foreach (var app in vpnSettings.SplitTunnelApps)
                {
                    var trimmed = app?.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    if (trimmed.Contains('\\') || trimmed.Contains('/')) procPaths.Add(trimmed);
                    else procNames.Add(trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".exe");
                }
                if (procNames.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { ["process_name"] = procNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), ["outbound"] = "proxy-active" });
                if (procPaths.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { ["process_path"] = procPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), ["outbound"] = "proxy-active" });

                finalOutbound = "direct";
                finalDnsServer = "local-dns";
            }
            else
            {
                finalOutbound = "proxy-active";
                finalDnsServer = "vpn-dns";
            }

            bool serverIsIp = System.Net.IPAddress.TryParse(serverHost, out _);
            string defaultResolver = (finalDnsServer == "vpn-dns" && serverIsIp) ? "vpn-dns" : "local-dns";

            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["level"] = "info", ["timestamp"] = true },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["dns"] = new Dictionary<string, object>
                {
                    ["servers"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["tag"] = "vpn-dns",
                            ["type"] = "https",
                            ["server"] = "1.1.1.1",
                            ["detour"] = "proxy-active"
                        },
                        new Dictionary<string, object>
                        {
                            ["tag"] = "local-dns",
                            ["type"] = "udp",
                            ["server"] = "1.1.1.1"
                        }
                    },
                    ["final"] = finalDnsServer
                },
                ["inbounds"] = inbounds,
                ["outbounds"] = outbounds,
                ["route"] = new Dictionary<string, object>
                {
                    ["auto_detect_interface"] = true,
                    ["default_domain_resolver"] = defaultResolver,
                    ["rules"] = routeRules,
                    ["final"] = finalOutbound
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        public static string BuildSmartBridgeObfuscatedJson(
            int localPort,
            Dictionary<string, object> customOutbound,
            int clashApiPort,
            string clashApiSecret)
        {
            var outboundCopy = new Dictionary<string, object>(customOutbound)
            {
                ["tag"] = "bridge-out"
            };

            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["level"] = "info", ["timestamp"] = true },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "firefox-bridge-in",
                        ["listen"] = "127.0.0.1",
                        ["listen_port"] = localPort
                    }
                },
                ["outbounds"] = new object[]
                {
                    outboundCopy,
                    new Dictionary<string, object> { ["type"] = "direct", ["tag"] = "direct" }
                },
                ["route"] = new Dictionary<string, object>
                {
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["inbound"] = new[] { "firefox-bridge-in" },
                            ["outbound"] = "bridge-out"
                        }
                    },
                    ["final"] = "bridge-out"
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        /// <summary>
        /// Smart Firefox Bridge -> Local Userspace WireGuard (127.0.0.1:25344, NO TUN adapter, NO admin needed).
        /// Safely coexists with Host RyanDPI when VM/VPN Harmony Mode is ON!
        /// </summary>
        public static string BuildSmartBridgeLocalWgJson(
            int localPort,
            ParsedWireGuardConfig activeConfig,
            int mtu,
            int clashApiPort,
            string clashApiSecret,
            (string Host, int Port)? endpointOverride = null)
        {
            var vpnDnsIp = activeConfig.DnsServers.FirstOrDefault(d => !d.Contains(':')) ?? "1.1.1.1";

            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["level"] = "info", ["timestamp"] = true },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["dns"] = new Dictionary<string, object>
                {
                    ["servers"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["tag"] = "vpn-dns",
                            ["type"] = "udp",
                            ["server"] = vpnDnsIp,
                            ["detour"] = "wg-bridge"
                        }
                    },
                    ["final"] = "vpn-dns"
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "firefox-bridge-in",
                        ["listen"] = "127.0.0.1",
                        ["listen_port"] = localPort
                    }
                },
                ["endpoints"] = new object[]
                {
                    BuildWireGuardEndpoint("wg-bridge", activeConfig, ClampMtu(mtu, activeConfig.Mtu), detour: "direct-wg", endpointOverride: endpointOverride)
                },
                ["outbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "selector",
                        ["tag"] = "bridge-out",
                        ["outbounds"] = new[] { "wg-bridge" },
                        ["default"] = "wg-bridge",
                        ["interrupt_exist_connections"] = false
                    },
                    new Dictionary<string, object>
                    {
                        ["type"] = "direct",
                        ["tag"] = "direct-wg",
                        ["connect_timeout"] = "10s"
                    }
                },
                ["route"] = new Dictionary<string, object>
                {
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["inbound"] = new[] { "firefox-bridge-in" },
                            ["outbound"] = "bridge-out"
                        }
                    },
                    ["final"] = "bridge-out"
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        /// <summary>
        /// Strict Fail-Closed Smart Firefox Bridge config when BOTH VM proxy and local WireGuard are unreachable:
        /// refuses every SOCKS5 connection via action="reject" so Firefox can NEVER leak the real ISP IP!
        /// </summary>
        public static string BuildSmartBridgeFailClosedJson(int localPort, int clashApiPort, string clashApiSecret)
        {
            var root = new Dictionary<string, object>
            {
                ["log"] = new Dictionary<string, object> { ["level"] = "info", ["timestamp"] = true },
                ["experimental"] = new Dictionary<string, object>
                {
                    ["clash_api"] = new Dictionary<string, object>
                    {
                        ["external_controller"] = $"127.0.0.1:{clashApiPort}",
                        ["secret"] = clashApiSecret
                    }
                },
                ["inbounds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "socks",
                        ["tag"] = "firefox-bridge-in",
                        ["listen"] = "127.0.0.1",
                        ["listen_port"] = localPort
                    }
                },
                ["outbounds"] = new object[]
                {
                    new Dictionary<string, object> { ["type"] = "direct", ["tag"] = "unused-direct" }
                },
                ["route"] = new Dictionary<string, object>
                {
                    ["rules"] = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["inbound"] = new[] { "firefox-bridge-in" },
                            ["action"] = "reject"
                        }
                    },
                    ["final"] = "unused-direct"
                }
            };

            return JsonSerializer.Serialize(root, JsonOpts);
        }

        private static Dictionary<string, object> BuildWireGuardEndpoint(
            string tag,
            ParsedWireGuardConfig cfg,
            int mtu,
            string? detour = null,
            (string Host, int Port)? endpointOverride = null)
        {
            var peer = new Dictionary<string, object>
            {
                ["address"] = endpointOverride?.Host ?? cfg.EndpointHost,
                ["port"] = endpointOverride?.Port ?? cfg.EndpointPort,
                ["public_key"] = cfg.PublicKey,
                ["allowed_ips"] = cfg.AllowedIps.ToArray()
            };

            if (!string.IsNullOrWhiteSpace(cfg.PresharedKey))
            {
                peer["pre_shared_key"] = cfg.PresharedKey;
            }
            // Always ensure PersistentKeepalive (default 25s) so NAT/VM sleep never leaves a zombie WireGuard session
            peer["persistent_keepalive_interval"] = (cfg.PersistentKeepalive.HasValue && cfg.PersistentKeepalive.Value > 0)
                ? cfg.PersistentKeepalive.Value
                : 25;

            var endpoint = new Dictionary<string, object>
            {
                ["type"] = "wireguard",
                ["tag"] = tag,
                ["mtu"] = mtu,
                ["address"] = cfg.Addresses.ToArray(),
                ["private_key"] = cfg.PrivateKey,
                ["peers"] = new object[] { peer }
            };

            // Explicit detour="direct" switches sing-box WireGuard to ClientBind, preventing
            // Windows WSAEINVAL ("listen udp6 [::]:port: An invalid argument was supplied")
            // when IPv6 (ms_tcpip6) is disabled on the physical NIC while auto_detect_interface=true!
            if (!string.IsNullOrWhiteSpace(detour))
            {
                endpoint["detour"] = detour;
            }

            return endpoint;
        }

        public static string[] BuildAllowedLanSourceCidrs(string? explicitHostIp)
        {
            if (!string.IsNullOrWhiteSpace(explicitHostIp))
            {
                var trimmed = explicitHostIp.Trim();
                var cidr = trimmed.Contains('/') ? trimmed : (trimmed.Contains(':') ? $"{trimmed}/128" : $"{trimmed}/32");
                return new[] { cidr, "127.0.0.0/8" };
            }

            return new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8" };
        }

        public static bool IsValidRfc1918LanBindIp(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return false;
            if (!System.Net.IPAddress.TryParse(ip.Trim(), out var parsed)) return false;
            if (parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            var b = parsed.GetAddressBytes();
            if (b[0] == 0 || b[0] == 127 || (b[0] == 169 && b[1] == 254)) return false;
            if (b[0] == 172 && b[1] == 19 && b[2] == 0) return false; // Our TUN subnet
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        private static int ClampMtu(int configuredMtu, int? profileMtu)
        {
            int mtu = profileMtu ?? configuredMtu;
            if (mtu <= 0) return 1280;
            if (mtu < 1280) return 1280;
            if (mtu > 1420) return 1420;
            return mtu;
        }
    }
}
