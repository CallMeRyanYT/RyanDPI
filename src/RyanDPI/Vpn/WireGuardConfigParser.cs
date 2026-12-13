using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace RyanDPI.Vpn
{
    public sealed class ParsedWireGuardConfig
    {
        public string SourceFileName { get; set; } = string.Empty;
        public string PrivateKey { get; set; } = string.Empty;
        public List<string> Addresses { get; set; } = new();
        public List<string> DnsServers { get; set; } = new();
        public int? Mtu { get; set; }

        public string PublicKey { get; set; } = string.Empty;
        public string? PresharedKey { get; set; }
        public List<string> AllowedIps { get; set; } = new();
        public string EndpointHost { get; set; } = string.Empty;
        public int EndpointPort { get; set; } = 51820;
        public int? PersistentKeepalive { get; set; }

        // Optional AmneziaWG anti-DPI obfuscation parameters
        public int? Jc { get; set; }
        public int? Jmin { get; set; }
        public int? Jmax { get; set; }
        public int? S1 { get; set; }
        public int? S2 { get; set; }
        public uint? H1 { get; set; }
        public uint? H2 { get; set; }
        public uint? H3 { get; set; }
        public uint? H4 { get; set; }

        public List<string> Comments { get; set; } = new();
        public string DetectedServerTag { get; set; } = string.Empty;
        public string DetectedKeyComment { get; set; } = string.Empty;

        public bool HasIpv6Address => Addresses.Any(a => a.Contains(':'));
        public bool HasIpv6AllowedIps => AllowedIps.Any(a => a.Contains(':'));
        public bool HasDualStack => HasIpv6Address || HasIpv6AllowedIps;
        public string EndpointDisplay => EndpointHost.Contains(':') ? $"[{EndpointHost}]:{EndpointPort}" : $"{EndpointHost}:{EndpointPort}";
    }

    public static class WireGuardConfigParser
    {
        // Matches server tags like "# NL-FREE#16", "# US-FREE#102", "# CH-JP#1", "# DE-12"
        private static readonly Regex ServerTagRegex = new(
            @"\b([A-Za-z]{2}(?:-[A-Za-z]{2})?-[A-Za-z0-9]+#\d+|[A-Za-z]{2}[-_]\d+|[A-Za-z]{2}-FREE#\d+)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool TryParse(string rawText, string fileName, out ParsedWireGuardConfig? config, out string error)
        {
            config = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawText))
            {
                error = "WireGuard configuration text is empty.";
                return false;
            }

            var parsed = new ParsedWireGuardConfig
            {
                SourceFileName = Path.GetFileName(fileName ?? string.Empty)
            };

            string currentSection = string.Empty;
            var lines = rawText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                if (trimmed.StartsWith("#") || trimmed.StartsWith(";"))
                {
                    var commentText = trimmed.TrimStart('#', ';').Trim();
                    if (!string.IsNullOrEmpty(commentText))
                    {
                        parsed.Comments.Add(commentText);
                        if (string.IsNullOrEmpty(parsed.DetectedKeyComment) &&
                            commentText.StartsWith("Key for ", StringComparison.OrdinalIgnoreCase))
                        {
                            parsed.DetectedKeyComment = commentText["Key for ".Length..].Trim();
                        }

                        var tagMatch = ServerTagRegex.Match(commentText);
                        if (tagMatch.Success && string.IsNullOrEmpty(parsed.DetectedServerTag))
                        {
                            parsed.DetectedServerTag = tagMatch.Groups[1].Value.ToUpperInvariant();
                        }
                    }
                    continue;
                }

                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    currentSection = trimmed[1..^1].Trim().ToLowerInvariant();
                    continue;
                }

                int eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;

                var key = trimmed[..eq].Trim().ToLowerInvariant();
                var val = StripInlineComment(trimmed[(eq + 1)..]).Trim();
                if (string.IsNullOrEmpty(val)) continue;

                if (currentSection == "interface")
                {
                    switch (key)
                    {
                        case "privatekey":
                            parsed.PrivateKey = val;
                            break;
                        case "address":
                            parsed.Addresses.AddRange(SplitCsv(val));
                            break;
                        case "dns":
                            parsed.DnsServers.AddRange(SplitCsv(val));
                            break;
                        case "mtu":
                            if (int.TryParse(val, out var mtu) && mtu >= 576 && mtu <= 9000)
                                parsed.Mtu = mtu;
                            break;
                        case "jc": if (int.TryParse(val, out var jc)) parsed.Jc = jc; break;
                        case "jmin": if (int.TryParse(val, out var jmin)) parsed.Jmin = jmin; break;
                        case "jmax": if (int.TryParse(val, out var jmax)) parsed.Jmax = jmax; break;
                        case "s1": if (int.TryParse(val, out var s1)) parsed.S1 = s1; break;
                        case "s2": if (int.TryParse(val, out var s2)) parsed.S2 = s2; break;
                        case "h1": if (uint.TryParse(val, out var h1)) parsed.H1 = h1; break;
                        case "h2": if (uint.TryParse(val, out var h2)) parsed.H2 = h2; break;
                        case "h3": if (uint.TryParse(val, out var h3)) parsed.H3 = h3; break;
                        case "h4": if (uint.TryParse(val, out var h4)) parsed.H4 = h4; break;
                    }
                }
                else if (currentSection == "peer")
                {
                    switch (key)
                    {
                        case "publickey":
                            parsed.PublicKey = val;
                            break;
                        case "presharedkey":
                            parsed.PresharedKey = val;
                            break;
                        case "allowedips":
                            parsed.AllowedIps.AddRange(SplitCsv(val));
                            break;
                        case "endpoint":
                            if (TryParseEndpointHostPort(val, out var epHost, out var epPort))
                            {
                                parsed.EndpointHost = epHost;
                                parsed.EndpointPort = epPort;
                            }
                            break;
                        case "persistentkeepalive":
                            if (int.TryParse(val, out var pka) && pka >= 0 && pka <= 3600)
                                parsed.PersistentKeepalive = pka;
                            break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(parsed.PrivateKey))
            {
                error = "Missing [Interface] PrivateKey.";
                return false;
            }
            if (parsed.Addresses.Count == 0)
            {
                error = "Missing [Interface] Address.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.PublicKey))
            {
                error = "Missing [Peer] PublicKey.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.EndpointHost) || parsed.EndpointPort <= 0)
            {
                error = "Missing or invalid [Peer] Endpoint (expected host:port or [ipv6]:port).";
                return false;
            }
            if (parsed.AllowedIps.Count == 0)
            {
                parsed.AllowedIps.Add("0.0.0.0/0");
                if (parsed.HasIpv6Address) parsed.AllowedIps.Add("::/0");
            }

            // Ensure CIDR masks exist on Address entries (sing-box requires CIDR notation like /32 or /128)
            for (int i = 0; i < parsed.Addresses.Count; i++)
            {
                var a = parsed.Addresses[i];
                if (!a.Contains('/'))
                {
                    parsed.Addresses[i] = a.Contains(':') ? $"{a}/128" : $"{a}/32";
                }
            }

            config = parsed;
            return true;
        }

        public static bool TryParseFile(string filePath, out ParsedWireGuardConfig? config, out string error)
        {
            config = null;
            error = string.Empty;
            try
            {
                if (!File.Exists(filePath))
                {
                    error = $"Config file not found: {filePath}";
                    return false;
                }
                var text = File.ReadAllText(filePath);
                return TryParse(text, Path.GetFileName(filePath), out config, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Dynamically discovers all WireGuard endpoint (Host, Port) pairs from the local user profiles directory
        /// so VM/VPN Harmony Mode excludes user WireGuard endpoints without ever hardcoding user IPs or ports.
        /// </summary>
        public static List<(string Host, int Port)> DiscoverLocalProfileEndpoints(string profilesDirectory)
        {
            var endpoints = new List<(string Host, int Port)>();
            try
            {
                if (!Directory.Exists(profilesDirectory)) return endpoints;
                foreach (var confFile in Directory.GetFiles(profilesDirectory, "*.conf", SearchOption.TopDirectoryOnly))
                {
                    if (TryParseFile(confFile, out var cfg, out _) && cfg != null)
                    {
                        var pair = (cfg.EndpointHost, cfg.EndpointPort);
                        if (!endpoints.Contains(pair))
                        {
                            endpoints.Add(pair);
                        }
                    }
                }
            }
            catch { }
            return endpoints;
        }

        public static bool TryParseEndpointHostPort(string raw, out string host, out int port)
        {
            host = string.Empty;
            port = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var s = raw.Trim();
            if (s.StartsWith("["))
            {
                int close = s.IndexOf(']');
                if (close <= 1 || close + 2 >= s.Length || s[close + 1] != ':') return false;
                host = s[1..close].Trim();
                if (!int.TryParse(s[(close + 2)..], out port) || port < 1 || port > 65535) return false;
                return IPAddress.TryParse(host, out _) || !string.IsNullOrWhiteSpace(host);
            }

            int colon = s.LastIndexOf(':');
            if (colon <= 0 || colon >= s.Length - 1) return false;
            host = s[..colon].Trim();
            if (!int.TryParse(s[(colon + 1)..], out port) || port < 1 || port > 65535) return false;
            return !string.IsNullOrWhiteSpace(host);
        }

        private static string StripInlineComment(string val)
        {
            // Keep base64 '=' intact; only strip '#' or ';' when preceded by whitespace (not part of base64/server tag)
            for (int i = 0; i < val.Length; i++)
            {
                if ((val[i] == '#' || val[i] == ';') && (i == 0 || char.IsWhiteSpace(val[i - 1])))
                {
                    return val[..i];
                }
            }
            return val;
        }

        private static IEnumerable<string> SplitCsv(string val) =>
            val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Where(s => !string.IsNullOrWhiteSpace(s));
    }
}
