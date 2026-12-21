using System.IO;
using System.Text.Json;
using System.Web;

namespace RyanDPI.Vpn
{
    public sealed class ParsedAnyVpnProfile
    {
        public VpnProtocolType Protocol { get; init; }
        public string SourceFileName { get; init; } = string.Empty;
        public string EndpointHost { get; init; } = string.Empty;
        public int EndpointPort { get; init; }
        public string ServerTag { get; init; } = string.Empty;
        public bool HasDualStack { get; init; }
        public ParsedWireGuardConfig? WireGuard { get; init; }
        public Dictionary<string, object>? SingBoxOutbound { get; init; }

        public string EndpointDisplay =>
            EndpointHost.Contains(':') ? $"[{EndpointHost}]:{EndpointPort}" : $"{EndpointHost}:{EndpointPort}";
    }

    /// <summary>
    /// Unified parser for RyanVPN supporting:
    ///   - Standard WireGuard (.conf)
    ///   - AmneziaWG (.conf with Jc/Jmin/Jmax/S1/S2/H1-H4)
    ///   - VLESS + Reality (vless:// URI or sing-box JSON)
    ///   - Hysteria2 (hysteria2:// / hy2:// URI or sing-box JSON)
    /// </summary>
    public static class ObfuscatedProtocolParser
    {
        public static bool TryParseAny(string rawText, string suggestedFileName, out ParsedAnyVpnProfile? profile, out string error)
        {
            profile = null;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(rawText))
            {
                error = "Configuration input is empty.";
                return false;
            }

            var trimmed = rawText.Trim();

            if (trimmed.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseVlessUri(trimmed, suggestedFileName, out profile, out error);
            }

            if (trimmed.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
            {
                return TryParseHysteria2Uri(trimmed, suggestedFileName, out profile, out error);
            }

            if (trimmed.StartsWith("{"))
            {
                return TryParseSingBoxOutboundJson(trimmed, suggestedFileName, out profile, out error);
            }

            if (WireGuardConfigParser.TryParse(trimmed, suggestedFileName, out var wg, out var wgErr) && wg != null)
            {
                var awg = AmneziaWgParams.FromWireGuardConfig(wg);
                profile = new ParsedAnyVpnProfile
                {
                    Protocol = awg.IsEnabled ? VpnProtocolType.AmneziaWG : VpnProtocolType.WireGuard,
                    SourceFileName = wg.SourceFileName,
                    EndpointHost = wg.EndpointHost,
                    EndpointPort = wg.EndpointPort,
                    ServerTag = wg.DetectedServerTag,
                    HasDualStack = wg.HasDualStack,
                    WireGuard = wg
                };
                return true;
            }

            error = wgErr;
            return false;
        }

        public static bool TryParseFile(string filePath, out ParsedAnyVpnProfile? profile, out string error)
        {
            profile = null;
            error = string.Empty;
            try
            {
                if (!File.Exists(filePath))
                {
                    error = $"Config file not found: {filePath}";
                    return false;
                }
                var text = File.ReadAllText(filePath);
                return TryParseAny(text, Path.GetFileName(filePath), out profile, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Parses standard VLESS+Reality (or VLESS+TLS) URI into a verified sing-box 1.14+ outbound object.
        /// Example: vless://uuid@server:443?encryption=none&amp;flow=xtls-rprx-vision&amp;security=reality&amp;sni=www.google.com&amp;fp=chrome&amp;pbk=...&amp;sid=...&amp;type=tcp#NL-Reality
        /// </summary>
        public static bool TryParseVlessUri(string uriText, string suggestedFileName, out ParsedAnyVpnProfile? profile, out string error)
        {
            profile = null;
            error = string.Empty;

            // Take first non-empty line if user pasted multi-line text
            var firstLine = uriText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (!Uri.TryCreate(firstLine, UriKind.Absolute, out var uri))
            {
                error = "Invalid vless:// URI syntax.";
                return false;
            }

            var uuid = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
            var host = uri.Host.Trim().Trim('[', ']');
            int port = uri.Port > 0 ? uri.Port : 443;
            if (string.IsNullOrWhiteSpace(uuid))
            {
                error = "VLESS URI is missing UUID.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(host))
            {
                error = "VLESS URI is missing server hostname/IP.";
                return false;
            }

            var query = ParseQueryString(uri.Query);
            string security = GetParam(query, "security", "reality").ToLowerInvariant();
            string sni = GetParam(query, "sni", GetParam(query, "servername", host));
            string pbk = GetParam(query, "pbk", GetParam(query, "publickey", string.Empty));
            string sid = GetParam(query, "sid", GetParam(query, "shortid", string.Empty));
            string fp = GetParam(query, "fp", "chrome");
            string flow = GetParam(query, "flow", string.Empty);
            string netType = GetParam(query, "type", "tcp").ToLowerInvariant();
            string tag = Uri.UnescapeDataString((uri.Fragment ?? string.Empty).TrimStart('#')).Trim();

            var outbound = new Dictionary<string, object>
            {
                ["type"] = "vless",
                ["tag"] = "proxy-active",
                ["server"] = host,
                ["server_port"] = port,
                ["uuid"] = uuid
            };

            if (!string.IsNullOrWhiteSpace(flow))
            {
                outbound["flow"] = flow;
            }

            if (security == "reality")
            {
                if (string.IsNullOrWhiteSpace(pbk))
                {
                    error = "VLESS Reality URI is missing public key (pbk=...).";
                    return false;
                }

                outbound["tls"] = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = sni,
                    ["utls"] = new Dictionary<string, object>
                    {
                        ["enabled"] = true,
                        ["fingerprint"] = string.IsNullOrWhiteSpace(fp) ? "chrome" : fp
                    },
                    ["reality"] = new Dictionary<string, object>
                    {
                        ["enabled"] = true,
                        ["public_key"] = pbk,
                        ["short_id"] = sid
                    }
                };
            }
            else if (security == "tls")
            {
                var tls = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = sni
                };
                if (!string.IsNullOrWhiteSpace(fp))
                {
                    tls["utls"] = new Dictionary<string, object>
                    {
                        ["enabled"] = true,
                        ["fingerprint"] = fp
                    };
                }
                if (GetParam(query, "allowInsecure", "0") == "1" || GetParam(query, "insecure", "0") == "1")
                {
                    tls["insecure"] = true;
                }
                outbound["tls"] = tls;
            }

            if (netType == "ws")
            {
                var wsPath = GetParam(query, "path", "/");
                var wsHost = GetParam(query, "host", sni);
                var transport = new Dictionary<string, object>
                {
                    ["type"] = "ws",
                    ["path"] = wsPath
                };
                if (!string.IsNullOrWhiteSpace(wsHost))
                {
                    transport["headers"] = new Dictionary<string, object> { ["Host"] = wsHost };
                }
                outbound["transport"] = transport;
            }
            else if (netType == "grpc")
            {
                var svcName = GetParam(query, "serviceName", GetParam(query, "path", string.Empty));
                outbound["transport"] = new Dictionary<string, object>
                {
                    ["type"] = "grpc",
                    ["service_name"] = svcName
                };
            }

            profile = new ParsedAnyVpnProfile
            {
                Protocol = VpnProtocolType.VlessReality,
                SourceFileName = Path.GetFileName(suggestedFileName ?? string.Empty),
                EndpointHost = host,
                EndpointPort = port,
                ServerTag = !string.IsNullOrWhiteSpace(tag) ? tag : host,
                HasDualStack = true,
                SingBoxOutbound = outbound
            };
            return true;
        }

        /// <summary>
        /// Parses standard Hysteria2 URI (hysteria2:// or hy2://) into a verified sing-box 1.14+ outbound object.
        /// Example: hysteria2://pass@server:443?sni=example.com&amp;obfs=salamander&amp;obfs-password=secret#DE-Hy2
        /// </summary>
        public static bool TryParseHysteria2Uri(string uriText, string suggestedFileName, out ParsedAnyVpnProfile? profile, out string error)
        {
            profile = null;
            error = string.Empty;

            var firstLine = uriText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (!Uri.TryCreate(firstLine, UriKind.Absolute, out var uri))
            {
                error = "Invalid hysteria2:// / hy2:// URI syntax.";
                return false;
            }

            var password = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
            var host = uri.Host.Trim().Trim('[', ']');
            int port = uri.Port > 0 ? uri.Port : 443;
            if (string.IsNullOrWhiteSpace(password))
            {
                error = "Hysteria2 URI is missing authentication password.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(host))
            {
                error = "Hysteria2 URI is missing server hostname/IP.";
                return false;
            }

            var query = ParseQueryString(uri.Query);
            string sni = GetParam(query, "sni", host);
            string obfs = GetParam(query, "obfs", string.Empty);
            string obfsPass = GetParam(query, "obfs-password", string.Empty);
            bool insecure = GetParam(query, "insecure", "0") == "1" ||
                            GetParam(query, "allowInsecure", "0") == "1" ||
                            GetParam(query, "insecure", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
            string tag = Uri.UnescapeDataString((uri.Fragment ?? string.Empty).TrimStart('#')).Trim();

            var outbound = new Dictionary<string, object>
            {
                ["type"] = "hysteria2",
                ["tag"] = "proxy-active",
                ["server"] = host,
                ["server_port"] = port,
                ["password"] = password,
                ["tls"] = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["server_name"] = sni,
                    ["insecure"] = insecure
                }
            };

            if (!string.IsNullOrWhiteSpace(obfs))
            {
                outbound["obfs"] = new Dictionary<string, object>
                {
                    ["type"] = obfs,
                    ["password"] = obfsPass
                };
            }

            if (int.TryParse(GetParam(query, "upmbps", string.Empty), out int upMbps) && upMbps > 0)
            {
                outbound["up_mbps"] = upMbps;
            }
            if (int.TryParse(GetParam(query, "downmbps", string.Empty), out int downMbps) && downMbps > 0)
            {
                outbound["down_mbps"] = downMbps;
            }

            profile = new ParsedAnyVpnProfile
            {
                Protocol = VpnProtocolType.Hysteria2,
                SourceFileName = Path.GetFileName(suggestedFileName ?? string.Empty),
                EndpointHost = host,
                EndpointPort = port,
                ServerTag = !string.IsNullOrWhiteSpace(tag) ? tag : host,
                HasDualStack = true,
                SingBoxOutbound = outbound
            };
            return true;
        }

        /// <summary>
        /// Parses a pasted sing-box outbound JSON (single outbound or full config containing outbounds[vless/hysteria2]).
        /// </summary>
        public static bool TryParseSingBoxOutboundJson(string jsonText, string suggestedFileName, out ParsedAnyVpnProfile? profile, out string error)
        {
            profile = null;
            error = string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(jsonText);
                var root = doc.RootElement;
                JsonElement outboundEl = root;

                if (root.ValueKind == JsonValueKind.Object &&
                    !root.TryGetProperty("type", out _) &&
                    root.TryGetProperty("outbounds", out var outs) &&
                    outs.ValueKind == JsonValueKind.Array)
                {
                    bool found = false;
                    foreach (var item in outs.EnumerateArray())
                    {
                        if (item.TryGetProperty("type", out var tEl))
                        {
                            var t = tEl.GetString() ?? "";
                            if (t.Equals("vless", StringComparison.OrdinalIgnoreCase) ||
                                t.Equals("hysteria2", StringComparison.OrdinalIgnoreCase))
                            {
                                outboundEl = item;
                                found = true;
                                break;
                            }
                        }
                    }
                    if (!found)
                    {
                        error = "JSON does not contain a 'vless' or 'hysteria2' outbound.";
                        return false;
                    }
                }

                if (!outboundEl.TryGetProperty("type", out var typeProp))
                {
                    error = "JSON outbound is missing 'type'.";
                    return false;
                }

                var typeStr = (typeProp.GetString() ?? string.Empty).ToLowerInvariant();
                VpnProtocolType proto = typeStr switch
                {
                    "vless" => VpnProtocolType.VlessReality,
                    "hysteria2" => VpnProtocolType.Hysteria2,
                    _ => throw new InvalidOperationException($"Unsupported JSON outbound type '{typeStr}'. Expected 'vless' or 'hysteria2'.")
                };

                string host = outboundEl.TryGetProperty("server", out var srvEl) ? (srvEl.GetString() ?? string.Empty) : string.Empty;
                int port = outboundEl.TryGetProperty("server_port", out var portEl) && portEl.TryGetInt32(out var p) ? p : 443;
                string tag = outboundEl.TryGetProperty("tag", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : host;
                if (string.IsNullOrWhiteSpace(host))
                {
                    error = "JSON outbound is missing 'server'.";
                    return false;
                }

                var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(outboundEl.GetRawText())
                    ?? new Dictionary<string, object>();
                dict["tag"] = "proxy-active";

                profile = new ParsedAnyVpnProfile
                {
                    Protocol = proto,
                    SourceFileName = Path.GetFileName(suggestedFileName ?? string.Empty),
                    EndpointHost = host,
                    EndpointPort = port,
                    ServerTag = !string.IsNullOrWhiteSpace(tag) ? tag : host,
                    HasDualStack = true,
                    SingBoxOutbound = dict
                };
                return true;
            }
            catch (Exception ex)
            {
                error = $"Invalid JSON config: {ex.Message}";
                return false;
            }
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query)) return dict;
            var cleaned = query.TrimStart('?');
            foreach (var part in cleaned.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var k = Uri.UnescapeDataString(part[..eq]).Trim();
                var v = Uri.UnescapeDataString(part[(eq + 1)..]).Trim();
                dict[k] = v;
            }
            return dict;
        }

        private static string GetParam(Dictionary<string, string> query, string key, string fallback) =>
            query.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;
    }
}
